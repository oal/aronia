using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

public sealed partial class AdminReadsTests
{
    // sites.tree: a page's address in the view

    [Fact]
    public async Task Sites_tree_gives_each_page_its_address_in_the_view_never_published_renamed_and_below_a_rename()
    {
        await using var host = await StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "about");
        var about = pages[0];
        var team = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("team", "Team", site: "main", parent: about));
        async Task<string?> UrlAsync(string page, string? changeset = null)
        {
            var tree = (await host.Authoring.GetJson($"sites/main/tree?root={page}&depth=0&limit=1" + (changeset is null ? "" : $"&changeset={changeset}"))).Expect(HttpStatusCode.OK).Json;
            return (string?)tree["items"]!.AsArray().Single(i => (string?)i!["id"] == page)!["url"];
        }

        // A page never published has the address its shared draft gives it (the preview opens there).
        var garden = await Entries.CreateAsync(host, Entries.LandingPage("garden", "Garden", site: "main", parent: root));
        Assert.Equal("/garden", await UrlAsync(garden));
        Assert.Equal("/about", await UrlAsync(about));

        // In a changeset: a page made there, a published page renamed there and the page below it, each at the address
        // the changeset gives it; the shared drafts keep the published ones.
        var view = await Cs.CreateAsync(host, "Spring");
        var made = Entries.LandingPage("talk", "Talk", site: "main", parent: root);
        made["changeset"] = view;
        var talk = await Entries.CreateAsync(host, made);
        Assert.Equal("/talk", await UrlAsync(talk, view));
        (await Cs.PatchAsync(host, about, view, new JsonObject { ["slug"] = "about-us" })).Expect(HttpStatusCode.OK);
        Assert.Equal("/about-us", await UrlAsync(about, view));
        Assert.Equal("/about-us/team", await UrlAsync(team, view));
        Assert.Equal("/about", await UrlAsync(about));
        Assert.Equal("/about/team", await UrlAsync(team));
        // The whole walk agrees with the rooted one.
        var walk = (await host.Authoring.GetJson($"sites/main/tree?changeset={view}&limit=50")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal("/about-us/team", (string?)walk.Single(i => (string?)i!["id"] == team)!["url"]);
        Assert.Equal("/", (string?)walk.Single(i => (string?)i!["id"] == root)!["url"]);
    }

    // entries.duplicate

    [Fact]
    public async Task Entries_duplicate_copies_every_part_as_a_draft_with_a_fresh_slug_and_goes_after_the_original_in_a_changeset()
    {
        await using var host = await StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "about", "contact");
        var about = pages[0];

        // In the shared drafts: about-copy, then about-copy-2 (the first copy's draft route holds about-copy).
        var first = (await host.Authoring.PostJson($"entries/{about}/duplicate")).Expect(HttpStatusCode.Created);
        Assert.StartsWith("/api/authoring/v1/entries/", first.Header("Location"));
        var copy = first.Json["entry"]!;
        Assert.NotEqual(about, (string?)copy["id"]);
        Assert.Equal("about-copy", (string?)copy["fields"]!["slug"]);
        Assert.Equal("Heading about", (string?)copy["fields"]!["heading"]);
        Assert.Equal("unpublished", (string?)copy["sys"]!["status"]);
        Assert.Equal(root, (string?)copy["sys"]!["parent"]);
        var second = (await host.Authoring.PostJson($"entries/{about}/duplicate")).Expect(HttpStatusCode.Created).Json["entry"]!;
        Assert.Equal("about-copy-2", (string?)second["fields"]!["slug"]);
        // Nothing was published.
        Assert.Null(await Cs.PublishedHeadingAsync(host, "/about-copy"));

        // A published page holding the next candidate is stepped over too.
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("contact-copy", "Taken", site: "main", parent: root));
        var contact = (await host.Authoring.PostJson($"entries/{pages[1]}/duplicate")).Expect(HttpStatusCode.Created).Json["entry"]!;
        Assert.Equal("contact-copy-2", (string?)contact["fields"]!["slug"]);

        // In a changeset: the copy is made there, right after the original in its view, and the shared drafts don't see it.
        var view = await Cs.CreateAsync(host, "Copies");
        var inView = (await host.Authoring.PostJson($"entries/{about}/duplicate", new JsonObject { ["changeset"] = view })).Expect(HttpStatusCode.Created).Json["entry"]!;
        var id = (string)inView["id"]!;
        Assert.Equal("about-copy-3", (string?)inView["fields"]!["slug"]);
        var tree = (await host.Authoring.GetJson($"sites/main/tree?changeset={view}&root={root}&depth=1&limit=200")).Expect(HttpStatusCode.OK).Json;
        var order = Ids(tree);
        Assert.Equal(order.IndexOf(about) + 1, order.IndexOf(id));
        (await host.Authoring.GetJson($"entries/{id}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");

        // Every variant: an article in en and nb gets both, each with its own fresh slug.
        var (author, docsRoot) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", author, parent: docsRoot));
        (await host.Authoring.PostJson($"entries/{article}/locales",
            new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "veiledning", ["heading"] = "Veiledning" } })).Expect(HttpStatusCode.Created);
        var both = (await host.Authoring.PostJson($"entries/{article}/duplicate")).Expect(HttpStatusCode.Created).Json["entry"]!;
        var copied = (string)both["id"]!;
        Assert.Equal("guide-copy", (string?)(await Cs.EntryAsync(host, copied, locale: "en"))["fields"]!["slug"]);
        var nb = await Cs.EntryAsync(host, copied, locale: "nb");
        Assert.Equal("veiledning-copy", (string?)nb["fields"]!["slug"]);
        Assert.Equal("Veiledning", (string?)nb["fields"]!["heading"]);

        // A singleton has one per site; a viewer can't write.
        var settings = (await host.Authoring.GetJson("entries?type=settings")).Json["items"]?.AsArray().FirstOrDefault();
        if (settings is not null)
        {
            (await host.Authoring.PostJson($"entries/{settings["id"]}/duplicate")).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
        }
        using var viewer = await ClientAsync(host, Viewer, "content:read");
        (await viewer.PostJson($"entries/{about}/duplicate")).Expect(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Entries_duplicate_gives_each_copy_its_own_slug_below_a_route_anchor()
    {
        await using var host = await StartAsync();
        async Task<string> Create(string type, string? site, JsonObject fields)
        {
            var body = new JsonObject { ["type"] = type, ["fields"] = fields };
            if (site is not null)
            {
                body["site"] = site;
            }
            return await Entries.CreateAndPublishAsync(host, body);
        }
        Task<(string Id, string Slug)> Duplicate(string id, string? changeset = null) => DuplicateAsync(host, id, changeset);
        var bikes = await Create("category", null, new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" });
        var cars = await Create("category", null, new JsonObject { ["name"] = "Cars", ["slug"] = "cars" });
        JsonObject Product(string slug, string category) => new() { ["slug"] = slug, ["name"] = slug, ["category"] = category };

        // The earlier copy published: its route is stored relative to the anchor. The same path under another anchor is free.
        await Create("product", "main", Product("roadster-copy", cars));
        var roadster = await Create("product", "main", Product("roadster", bikes));
        foreach (var slug in new[] { "roadster-copy", "roadster-copy-2" })
        {
            var copy = await Duplicate(roadster);
            Assert.Equal(slug, copy.Slug);
            await Routes.PublishAsync(host, copy.Id);
            Assert.Equal(copy.Id, await Routes.EntryAtAsync(host, $"/products/bikes/{slug}"));
        }

        // The earlier copy still a draft: its route is stored as the full path.
        var tandem = await Create("product", "main", Product("tandem", bikes));
        var first = await Duplicate(tandem);
        var second = await Duplicate(tandem);
        Assert.Equal(("tandem-copy", "tandem-copy-2"), (first.Slug, second.Slug));
        await Routes.PublishAsync(host, first.Id);
        await Routes.PublishAsync(host, second.Id);

        // The original with draft changes, and the copies in a changeset.
        var gravel = await Create("product", "main", Product("gravel", bikes));
        await Routes.PublishAsync(host, (await Duplicate(gravel)).Id);
        (await host.Authoring.PatchJson($"entries/{gravel}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Gravel, edited" } })).Expect(HttpStatusCode.OK);
        Assert.Equal("gravel-copy-2", (await Duplicate(gravel)).Slug);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Copies" })).Expect(HttpStatusCode.Created).Json["id"]!;
        Assert.Equal("gravel-copy-3", (await Duplicate(gravel, changeset)).Slug);
        Assert.Equal("gravel-copy-4", (await Duplicate(gravel, changeset)).Slug);
    }

    /// <summary>A copy's slug is free where a draft moves its path and where the path is now, so the copy and the move publish in either order.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Entries_duplicate_gives_each_copy_its_own_slug_below_a_drafted_mount_move(bool inChangeset, bool moveFirst)
    {
        await using var host = await Routes.StartAsync();
        var news = await Routes.PageAsync(host, "news", await Routes.PageAsync(host, "home"));
        await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("u"));
        var changeset = inChangeset ? await Cs.CreateAsync(host) : null;
        (await Routes.SlugAsync(host, news, "blog", changeset)).Expect(HttpStatusCode.OK);
        async Task<string> Draft(JsonObject page) => await Entries.CreateAsync(host, changeset is null ? page : page.With("changeset", changeset));

        // Taken at the published address only (a copy published before the move), then at the drafted address only.
        await Entries.CreateAndPublishAsync(host, Routes.Story("u-copy"));
        var year = await Draft(Entries.LandingPage("2027", site: "main", parent: news));
        await Draft(Entries.LandingPage("u-copy-2", site: "main", parent: year));
        var first = await DuplicateAsync(host, story, changeset);
        var second = await DuplicateAsync(host, story, changeset);
        Assert.Equal(("u-copy-3", "u-copy-4"), (first.Slug, second.Slug));
        // A changeset that doesn't move the mount still avoids the copies the shared drafts have below the moved one.
        Assert.Equal(inChangeset ? "u-copy-2" : "u-copy-5", (await DuplicateAsync(host, story, await Cs.CreateAsync(host))).Slug);

        if (changeset is not null)
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        }
        else
        {
            foreach (var id in moveFirst ? new[] { news, first.Id, second.Id } : [first.Id, second.Id, news])
            {
                await Routes.PublishAsync(host, id);
            }
        }
        Assert.Equal(first.Id, await Routes.EntryAtAsync(host, "/blog/2027/u-copy-3"));
        Assert.Equal(second.Id, await Routes.EntryAtAsync(host, "/blog/2027/u-copy-4"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Entries_duplicate_gives_each_copy_its_own_slug_below_a_drafted_reference_prefix(bool inChangeset)
    {
        await using var host = await StartAsync();
        var category = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } });
        var product = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Roadster", ["category"] = category },
        });
        var changeset = inChangeset ? await Cs.CreateAsync(host) : null;
        (await Routes.SlugAsync(host, category, "cycles", changeset)).Expect(HttpStatusCode.OK);

        // The first copy is published while the prefix's move is still a draft; the next are drafts below the moved prefix.
        var published = await DuplicateAsync(host, product);
        await Routes.PublishAsync(host, published.Id);
        var first = await DuplicateAsync(host, product, changeset);
        var second = await DuplicateAsync(host, product, changeset);
        Assert.Equal(("roadster-copy", "roadster-copy-2", "roadster-copy-3"), (published.Slug, first.Slug, second.Slug));
        if (changeset is not null)
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        }
        else
        {
            foreach (var id in new[] { first.Id, category, second.Id })
            {
                await Routes.PublishAsync(host, id);
            }
        }
        Assert.Equal(first.Id, await Routes.EntryAtAsync(host, "/products/cycles/roadster-copy-2"));
        Assert.Equal(second.Id, await Routes.EntryAtAsync(host, "/products/cycles/roadster-copy-3"));
    }

    [Fact]
    public async Task Entries_duplicate_checks_the_published_address_when_a_draft_cleared_what_the_path_needs()
    {
        await using var host = await Routes.StartAsync();
        await Routes.SettingsAsync(host, await Routes.PageAsync(host, "news", await Routes.PageAsync(host, "home")));
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("u"));
        await Entries.CreateAndPublishAsync(host, Routes.Story("u-copy"));
        (await host.Authoring.PatchJson($"entries/{story}", new JsonObject { ["unset"] = new JsonArray("publishedOn") })).Expect(HttpStatusCode.OK);

        Assert.Equal("u-copy-2", (await DuplicateAsync(host, story)).Slug);
    }

    private static async Task<(string Id, string Slug)> DuplicateAsync(AroniaTestHost host, string id, string? changeset = null)
    {
        var entry = (await host.Authoring.PostJson($"entries/{id}/duplicate", changeset is null ? new JsonObject() : new JsonObject { ["changeset"] = changeset }))
            .Expect(HttpStatusCode.Created).Json["entry"]!;
        return ((string)entry["id"]!, (string)entry["fields"]!["slug"]!);
    }

    // entries.diff

    [Fact]
    public async Task Entries_diff_compares_versions_drafts_and_what_is_published()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("diff", "First", author, parent: root));
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Second" }, "en")).Expect(HttpStatusCode.OK);

        // The default: what is published against the shared draft, the default locale's parts.
        var diff = (await host.Authoring.GetJson($"entries/{article}/diff")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)diff["from"]);
        Assert.Equal("draft", (string?)diff["to"]);
        var en = diff["parts"]!.AsArray().Single(p => (string?)p!["locale"] == "en")!;
        var change = en["changes"]!.AsArray().Single()!;
        Assert.Equal("heading", (string?)change["path"]);
        Assert.Equal("First", (string?)change["before"]);
        Assert.Equal("Second", (string?)change["after"]);
        Assert.Empty(diff["parts"]!.AsArray().Single(p => p!["locale"] is null)!["changes"]!.AsArray());

        // A changeset's draft.
        var view = await Cs.CreateAsync(host, "Rewrite");
        (await Cs.PatchAsync(host, article, view, new JsonObject { ["heading"] = "Third" }, "en")).Expect(HttpStatusCode.OK);
        var inView = (await host.Authoring.GetJson($"entries/{article}/diff?changeset={view}&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Third", (string?)inView["parts"]!.AsArray().Single(p => (string?)p!["locale"] == "en")!["changes"]![0]!["after"]);

        // Versions: the published one against the draft, and two versions of the same part.
        var versions = (await host.Authoring.GetJson($"entries/{article}/versions?locale=en")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var published = (string)versions.First(v => (string?)v!["kind"] == "published")!["id"]!;
        // Each version names who made it (M12-B: the admin's history shows the name).
        Assert.All(versions, v => Assert.Equal("Local developer", (string?)v!["actor"]!["name"]));
        Assert.Equal("Local developer", (string?)(await host.Authoring.GetJson($"entries/{article}/versions/{published}")).Expect(HttpStatusCode.OK).Json["version"]!["actor"]!["name"]);
        var fromVersion = (await host.Authoring.GetJson($"entries/{article}/diff?from={published}&to=draft")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("en", (string?)fromVersion["parts"]!.AsArray().Single()!["locale"]);
        Assert.Equal("Second", (string?)fromVersion["parts"]![0]!["changes"]![0]!["after"]);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        var after = (await host.Authoring.GetJson($"entries/{article}/versions?locale=en&kind=published")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var between = (await host.Authoring.GetJson($"entries/{article}/diff?from={published}&to={after[0]!["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Second", (string?)between["parts"]![0]!["changes"]![0]!["after"]);

        // Two parts' versions, and a bad side, are refused.
        var invariant = (await host.Authoring.GetJson($"entries/{article}/versions?locale=invariant")).Expect(HttpStatusCode.OK).Json["items"]![0]!["id"];
        (await host.Authoring.GetJson($"entries/{article}/diff?from={published}&to={invariant}")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.GetJson($"entries/{article}/diff?from=yesterday")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    // entries.events

    [Fact]
    public async Task Entries_events_pages_newest_first_and_keeps_other_events_to_audit_read_or_their_actor()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("events", "First", author, parent: root));
        using var editor = await ClientAsync(host, Editor, "content:read", "content:write");
        (await editor.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Second" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK);

        static List<string> Types(JsonNode page) => [.. page["items"]!.AsArray().Select(e => (string)e!["type"]!)];
        var all = (await host.Authoring.GetJson($"entries/{article}/events?limit=100")).Expect(HttpStatusCode.OK).Json;
        var types = Types(all);
        Assert.Equal("entry.draftSaved", types[0]);
        Assert.Contains("entry.published", types);
        Assert.Equal("entry.created", types[^1]);
        // Who did it, with a name.
        var saved = all["items"]![0]!;
        Assert.Equal("user", (string?)saved["actor"]!["kind"]);
        Assert.Equal(Editor, (string?)saved["actor"]!["name"]);
        Assert.Equal("Local developer", (string?)all["items"]!.AsArray().Last()!["actor"]!["name"]);

        // A page at a time.
        var paged = new List<string>();
        string? cursor = null;
        do
        {
            var page = (await host.Authoring.GetJson($"entries/{article}/events?limit=1{(cursor is null ? "" : "&cursor=" + cursor)}")).Expect(HttpStatusCode.OK).Json;
            paged.AddRange(Types(page));
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        Assert.Equal(types, paged);

        // An event outside the content's own (a refused operation): the local developer (audit.read) sees both, the
        // editor only the one it did, a viewer neither.
        var editorActor = await Database.ScalarTextAsync(host, "SELECT actor::text FROM aronia.events WHERE entry_id = $1 AND type = 'entry.draftSaved' ORDER BY position DESC LIMIT 1", Guid.Parse(article));
        await Database.ExecuteAsync(host,
            """
            INSERT INTO aronia.events (id, type, retention, entry_id, actor, payload, at) VALUES
                (gen_random_uuid(), 'operation.refused', 'audit', $1, '{"kind":"user","id":"someone-else","client":null}', '{}', now()),
                (gen_random_uuid(), 'operation.refused', 'audit', $1, $2::jsonb, '{}', now())
            """, Guid.Parse(article), editorActor!);
        Assert.Equal(2, Types((await host.Authoring.GetJson($"entries/{article}/events?limit=100")).Expect(HttpStatusCode.OK).Json).Count(t => t == "operation.refused"));
        Assert.Single(Types((await editor.GetJson($"entries/{article}/events?limit=100")).Expect(HttpStatusCode.OK).Json), t => t == "operation.refused");
        using var viewer = await ClientAsync(host, Viewer, "content:read");
        var seen = Types((await viewer.GetJson($"entries/{article}/events?limit=100")).Expect(HttpStatusCode.OK).Json);
        Assert.DoesNotContain("operation.refused", seen);
        Assert.Contains("entry.draftSaved", seen);
        (await host.Authoring.GetJson($"entries/{article}/events?cursor=x")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
    }

    // drafts.list and drafts.discard

    [Fact]
    public async Task Drafts_list_shows_every_layers_draft_with_who_wrote_it()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("drafts", "First", author, parent: root));
        Assert.Empty((await host.Authoring.GetJson($"entries/{article}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());

        using var editor = await ClientAsync(host, Editor, "content:read", "content:write");
        (await editor.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Shared" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK);
        var view = await Cs.CreateAsync(host, "Rewrite");
        (await Cs.PatchAsync(host, article, view, new JsonObject { ["heading"] = "In a changeset" }, "en")).Expect(HttpStatusCode.OK);
        var gone = await Cs.CreateAsync(host, "Abandoned");
        (await Cs.PatchAsync(host, article, gone, new JsonObject { ["heading"] = "Gone" }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"changesets/{gone}/abandon")).Expect(HttpStatusCode.OK);

        var items = (await host.Authoring.GetJson($"entries/{article}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var shared = items.Single(d => d!["changeset"] is null && (string?)d["locale"] == "en")!;
        Assert.Equal(["heading"], JsonAssert.Strings(shared["changedFields"]));
        Assert.Equal(Editor, (string?)shared["updatedBy"]!["name"]);
        var inView = items.Single(d => (string?)d!["changeset"]?["id"] == view && (string?)d["locale"] == "en")!;
        Assert.Equal("Rewrite", (string?)inView["changeset"]!["title"]);
        Assert.Equal("open", (string?)inView["changeset"]!["state"]);
        Assert.DoesNotContain(items, d => (string?)d!["changeset"]?["id"] == gone);
        // The shared draft comes first.
        Assert.Null(items[0]!["changeset"]);
    }

    [Fact]
    public async Task Drafts_list_shows_what_unfinished_changesets_record_without_a_draft()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var page = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", author, parent: root));
        var other = await Entries.CreateAndPublishAsync(host, Entries.Article("other", "Other", author, parent: root));

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var wholeDown = await Cs.CreateAsync(host, "Whole unpublish");
        (await host.Authoring.PostJson($"entries/{page}/unpublish", new JsonObject { ["changeset"] = wholeDown })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{wholeDown}/request-review")).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var localeDown = await Cs.CreateAsync(host, "One language");
        (await host.Authoring.PostJson($"entries/{page}/unpublish", new JsonObject { ["changeset"] = localeDown, ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var deleted = await Cs.CreateAsync(host, "Delete");
        (await host.Authoring.PostJson($"entries/{page}/delete", new JsonObject { ["changeset"] = deleted })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var moved = await Cs.CreateAsync(host, "Move");
        (await host.Authoring.PostJson($"entries/{page}/move", new JsonObject { ["changeset"] = moved, ["parent"] = other })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var restricted = await Cs.CreateAsync(host, "Visibility");
        (await host.Authoring.PostJson($"entries/{page}/visibility", new JsonObject { ["changeset"] = restricted, ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var ends = await Cs.CreateAsync(host, "Publish until");
        (await host.Authoring.PostJson($"entries/{page}/publish-until", new JsonObject { ["changeset"] = ends, ["publishUntil"] = host.Clock.GetUtcNow().AddDays(30).ToString("O") })).Expect(HttpStatusCode.OK);

        var answer = (await host.Authoring.GetJson($"entries/{page}/drafts")).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(answer["items"]!.AsArray());
        var changes = answer["changes"]!.AsArray();
        // The most recently written changeset first; then its id, kind and locale.
        Assert.Equal([ends, restricted, moved, deleted, localeDown, wholeDown], changes.Select(c => (string)c!["changeset"]!["id"]!).ToList());

        var whole = changes.Single(c => (string?)c!["changeset"]?["id"] == wholeDown)!;
        Assert.Equal("unpublish", (string?)whole["kind"]);
        Assert.Null(whole["locale"]);
        Assert.Equal("Whole unpublish", (string?)whole["changeset"]!["title"]);
        Assert.Equal("named", (string?)whole["changeset"]!["kind"]);
        Assert.Equal("in_review", (string?)whole["changeset"]!["state"]);
        Assert.Equal("Local developer", (string?)whole["changeset"]!["owner"]!["name"]);
        Assert.Equal("local-developer", (string?)whole["changeset"]!["owner"]!["id"]);

        var locale = changes.Single(c => (string?)c!["changeset"]?["id"] == localeDown)!;
        Assert.Equal("unpublish", (string?)locale["kind"]);
        Assert.Equal("nb", (string?)locale["locale"]);
        Assert.Equal("open", (string?)locale["changeset"]!["state"]);
        Assert.Equal("Delete", (string?)changes.Single(c => (string?)c!["changeset"]?["id"] == deleted)!["changeset"]!["title"]);
        Assert.Equal("delete", (string?)changes.Single(c => (string?)c!["changeset"]?["id"] == deleted)!["kind"]);
        Assert.Null(changes.Single(c => (string?)c!["changeset"]?["id"] == deleted)!["locale"]);
        Assert.Equal("move", (string?)changes.Single(c => (string?)c!["changeset"]?["id"] == moved)!["kind"]);
        Assert.Equal("visibility", (string?)changes.Single(c => (string?)c!["changeset"]?["id"] == restricted)!["kind"]);
        Assert.Equal("publishUntil", (string?)changes.Single(c => (string?)c!["changeset"]?["id"] == ends)!["kind"]);
    }

    [Fact]
    public async Task Drafts_list_orders_changes_within_one_changeset_by_kind_and_locale()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var page = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", author, parent: root));
        var other = await Entries.CreateAndPublishAsync(host, Entries.Article("other", "Other", author, parent: root));
        var view = await Cs.CreateAsync(host, "Everything at once");

        (await host.Authoring.PostJson($"entries/{page}/move", new JsonObject { ["changeset"] = view, ["parent"] = other })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/visibility", new JsonObject { ["changeset"] = view, ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish-until", new JsonObject { ["changeset"] = view, ["publishUntil"] = host.Clock.GetUtcNow().AddDays(30).ToString("O") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/unpublish", new JsonObject { ["changeset"] = view })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/unpublish", new JsonObject { ["changeset"] = view, ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/unpublish", new JsonObject { ["changeset"] = view, ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);

        var changes = (await host.Authoring.GetJson($"entries/{page}/drafts")).Expect(HttpStatusCode.OK).Json["changes"]!.AsArray();
        Assert.All(changes, c => Assert.Equal(view, (string?)c!["changeset"]!["id"]));
        Assert.Equal(
            [("move", (string?)null), ("publishUntil", (string?)null), ("unpublish", (string?)null), ("unpublish", "en"), ("unpublish", "nb"), ("visibility", (string?)null)],
            changes.Select(c => ((string)c!["kind"]!, (string?)c["locale"])).ToList());
    }

    [Fact]
    public async Task Drafts_list_lists_a_change_in_a_failed_changeset()
    {
        await using var host = await StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var failed = await Cs.CreateAsync(host, "Failed takedown");
        (await host.Authoring.PostJson($"entries/{page}/unpublish", new JsonObject { ["changeset"] = failed })).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET state = 'failed' WHERE id = $1::uuid", Guid.Parse(failed));

        var answer = (await host.Authoring.GetJson($"entries/{page}/drafts")).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(answer["items"]!.AsArray());
        var change = Assert.Single(answer["changes"]!.AsArray())!;
        Assert.Equal(failed, (string?)change["changeset"]!["id"]);
        Assert.Equal("Failed takedown", (string?)change["changeset"]!["title"]);
        Assert.Equal("named", (string?)change["changeset"]!["kind"]);
        Assert.Equal("failed", (string?)change["changeset"]!["state"]);
        Assert.Equal("local-developer", (string?)change["changeset"]!["owner"]!["id"]);
        Assert.Equal("Local developer", (string?)change["changeset"]!["owner"]!["name"]);
        Assert.Equal("unpublish", (string?)change["kind"]);
        Assert.Null(change["locale"]);
    }

    [Fact]
    public async Task Drafts_list_drops_changes_of_abandoned_and_published_changesets()
    {
        await using var host = await StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];

        var abandoned = await Cs.CreateAsync(host, "Abandoned");
        (await host.Authoring.PostJson($"entries/{page}/unpublish", new JsonObject { ["changeset"] = abandoned })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"changesets/{abandoned}/abandon")).Expect(HttpStatusCode.OK);
        Assert.Empty((await host.Authoring.GetJson($"entries/{page}/drafts")).Expect(HttpStatusCode.OK).Json["changes"]!.AsArray());

        var published = await Cs.CreateAsync(host, "Published");
        (await host.Authoring.PostJson($"entries/{page}/unpublish", new JsonObject { ["changeset"] = published })).Expect(HttpStatusCode.OK);
        Assert.Single((await host.Authoring.GetJson($"entries/{page}/drafts")).Expect(HttpStatusCode.OK).Json["changes"]!.AsArray());
        (await host.Authoring.PostJson($"changesets/{published}/publish")).Expect(HttpStatusCode.OK);
        Assert.Empty((await host.Authoring.GetJson($"entries/{page}/drafts")).Expect(HttpStatusCode.OK).Json["changes"]!.AsArray());
    }

    [Fact]
    public async Task Drafts_list_lists_a_changeset_with_a_draft_and_a_move_in_both_lists()
    {
        await using var host = await StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var page = pages[0];
        var view = await Cs.CreateAsync(host, "Both");
        (await Cs.PatchAsync(host, page, view, new JsonObject { ["heading"] = "In the changeset" }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/move", new JsonObject { ["changeset"] = view, ["parent"] = pages[1] })).Expect(HttpStatusCode.OK);

        var answer = (await host.Authoring.GetJson($"entries/{page}/drafts")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(view, (string?)answer["items"]!.AsArray().Single()!["changeset"]!["id"]);
        Assert.Equal(view, (string?)answer["changes"]!.AsArray().Single()!["changeset"]!["id"]);
        Assert.Equal("move", (string?)answer["changes"]!.AsArray().Single()!["kind"]);
    }

    [Fact]
    public async Task Drafts_list_shows_a_takedown_after_more_than_20_scheduled_changesets()
    {
        await using var host = await StartAsync();
        var (root, _) = await Cs.PagesAsync(host, "only");
        var pages = new List<string>();
        for (var i = 0; i < 22; i++)
        {
            pages.Add(await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"p{i}", $"Page {i}", site: "main", parent: root)));
        }
        var target = pages[^1];
        var first20 = new List<string>();
        for (var i = 0; i < 21; i++)
        {
            var cs = await Cs.CreateAsync(host, $"Scheduled {i}");
            (await host.Authoring.PostJson($"entries/{pages[i]}/unpublish", new JsonObject { ["changeset"] = cs })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddMinutes(i + 1).ToString("O") })).Expect(HttpStatusCode.OK);
            first20.Add(cs);
        }
        var last = await Cs.CreateAsync(host, "Scheduled takedown after the first 20");
        (await host.Authoring.PostJson($"entries/{target}/unpublish", new JsonObject { ["changeset"] = last })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{last}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(2).ToString("O") })).Expect(HttpStatusCode.OK);

        // The first 20 scheduled changesets don't include the one that takes the page down.
        var listed = (await host.Authoring.GetJson("changesets?state=scheduled&sort=publishAt&limit=20")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(first20.Take(20), listed.Select(c => (string)c!["id"]!));
        Assert.DoesNotContain(last, listed.Select(c => (string)c!["id"]!));

        // drafts.list still shows it, with no limit.
        var changes = (await host.Authoring.GetJson($"entries/{target}/drafts")).Expect(HttpStatusCode.OK).Json["changes"]!.AsArray();
        var change = Assert.Single(changes)!;
        Assert.Equal(last, (string?)change["changeset"]!["id"]);
        Assert.Equal("unpublish", (string?)change["kind"]);
        Assert.Equal("scheduled", (string?)change["changeset"]!["state"]);
    }

    [Fact]
    public async Task Drafts_list_shows_a_change_to_an_actor_limited_to_its_site()
    {
        const string writerId = "main-writer@example.com";
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:mainWriter:0"] = "content.read",
            ["Aronia:Access:Roles:mainWriter:1"] = "content.write",
            ["Aronia:Access:Roles:mainWriter:2"] = "content.publish",
            ["Aronia:Access:Roles:mainWriter:3"] = "content.delete",
            ["Aronia:Access:Roles:mainWriter:4"] = "content.visibility",
            [$"Aronia:Access:Grants:{writerId}:Roles:0"] = "mainWriter",
            [$"Aronia:Access:Grants:{writerId}:Site"] = "main",
        });
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        using var writer = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(writerId, "Main writer", ["admin"], Ct));
        var changeset = (await writer.PostJson("changesets", new JsonObject { ["title"] = "Take down" })).Expect(HttpStatusCode.Created).Json;
        var id = (string)changeset["id"]!;
        (await writer.PostJson($"entries/{page}/unpublish", new JsonObject { ["changeset"] = id })).Expect(HttpStatusCode.OK);

        var changes = (await writer.GetJson($"entries/{page}/drafts")).Expect(HttpStatusCode.OK).Json["changes"]!.AsArray();
        var change = Assert.Single(changes)!;
        Assert.Equal(id, (string?)change["changeset"]!["id"]);
        Assert.Equal("unpublish", (string?)change["kind"]);
        Assert.Equal(writerId, (string?)change["changeset"]!["owner"]!["id"]);
    }

    [Fact]
    public async Task Drafts_discard_keeps_a_checkpoint_shows_the_loss_in_its_dry_run_and_restores()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("discard", "First", author, parent: root));
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Lost work" }, "en")).Expect(HttpStatusCode.OK);

        // The dry run shows what goes and changes nothing.
        var dry = (await host.Authoring.PostJson($"entries/{article}/drafts/discard?dryRun=true")).Expect(HttpStatusCode.OK).Json;
        var part = dry["parts"]!.AsArray().Single()!;
        Assert.Equal("en", (string?)part["locale"]);
        Assert.Equal(["heading"], JsonAssert.Strings(part["changedFields"]));
        Assert.Equal("Lost work", (string?)(await Cs.EntryAsync(host, article, locale: "en"))["fields"]!["heading"]);

        // For real: the draft goes, the checkpoint keeps it, and restoring it brings it back.
        var done = (await host.Authoring.PostJson($"entries/{article}/drafts/discard")).Expect(HttpStatusCode.OK).Json;
        var checkpoint = done["parts"]![0]!["checkpoint"]!;
        Assert.Equal("discard", (string?)checkpoint["reason"]);
        Assert.Equal("Local developer", (string?)checkpoint["actor"]!["name"]);
        var now = await Cs.EntryAsync(host, article, locale: "en");
        Assert.Equal("First", (string?)now["fields"]!["heading"]);
        Assert.Equal("published", (string?)now["sys"]!["status"]);
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.draftDiscarded"));
        (await host.Authoring.PostJson($"entries/{article}/versions/{checkpoint["id"]}/restore", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        Assert.Equal("Lost work", (string?)(await Cs.EntryAsync(host, article, locale: "en"))["fields"]!["heading"]);

        // A changeset's draft, one locale; the shared draft stays.
        var view = await Cs.CreateAsync(host, "Rewrite");
        (await Cs.PatchAsync(host, article, view, new JsonObject { ["heading"] = "In the changeset" }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/drafts/discard", new JsonObject { ["changeset"] = view, ["locale"] = "en" })).Expect(HttpStatusCode.OK);
        // The changeset's view is what is published again (a changeset forks from what is published).
        Assert.Equal("First", (string?)(await Cs.EntryAsync(host, article, view, "en"))["fields"]!["heading"]);
        Assert.Equal("Lost work", (string?)(await Cs.EntryAsync(host, article, locale: "en"))["fields"]!["heading"]);

        // Nothing left to discard there; an entry the changeset made is removed instead.
        (await host.Authoring.PostJson($"entries/{article}/drafts/discard", new JsonObject { ["changeset"] = view })).Problem(HttpStatusCode.NotFound, "not_found", "draft");
        var made = Entries.Article("made", "Made here", author, parent: root);
        made["changeset"] = view;
        var created = await Entries.CreateAsync(host, made);
        (await host.Authoring.PostJson($"entries/{created}/drafts/discard", new JsonObject { ["changeset"] = view })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        // An agent client confirms a discard with its dry run's token (it is destructive).
        using var agent = host.CreateAuthoringClient();
        agent.DefaultRequestHeaders.Add("Aronia-Client", "Claude");
        agent.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Again" }, "en")).Expect(HttpStatusCode.OK);
        var body = new JsonObject { ["target"] = "shared" };
        (await agent.PostJson($"entries/{article}/drafts/discard", body)).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        var token = (await agent.PostJson($"entries/{article}/drafts/discard?dryRun=true", body)).Expect(HttpStatusCode.OK).Header("Aronia-Confirm-Token");
        Assert.NotNull(token);
        (await agent.PostJson($"entries/{article}/drafts/discard", body, r => r.Headers.Add("Aronia-Confirm-Token", token!))).Expect(HttpStatusCode.OK);
        Assert.Equal("First", (string?)(await Cs.EntryAsync(host, article, locale: "en"))["fields"]!["heading"]);
    }

    [Fact]
    public async Task Changesets_addEntry_move_takes_the_shared_draft_into_the_changeset_and_keeps_a_checkpoint()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("move", "First", author, parent: root));
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Started in shared" }, "en")).Expect(HttpStatusCode.OK);
        var view = await Cs.CreateAsync(host, "Moved here");

        (await host.Authoring.PostJson($"changesets/{view}/entries", new JsonObject { ["entry"] = article, ["move"] = true })).Expect(HttpStatusCode.OK);
        Assert.Equal("Started in shared", (string?)(await Cs.EntryAsync(host, article, view, "en"))["fields"]!["heading"]);
        var shared = await Cs.EntryAsync(host, article, locale: "en");
        Assert.Equal("First", (string?)shared["fields"]!["heading"]);
        var checkpoints = (await host.Authoring.GetJson($"entries/{article}/versions?kind=checkpoint")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var kept = checkpoints.Single(v => (string?)v!["reason"] == "discard")!;
        Assert.Contains(view, (string?)kept["note"]);

        // move takes its draft from shared and discards it: from=changeset or discardShared=false contradict it.
        (await host.Authoring.PostJson($"changesets/{view}/entries", new JsonObject { ["entry"] = article, ["move"] = true, ["from"] = "published" }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    // uploads.file

    [Fact]
    public async Task Uploads_file_serves_a_blob_and_unsigned_transforms_with_safe_headers()
    {
        await using var host = await StartAsync();
        var png = MediaTests.Jpeg(64, 48);
        var sha = await UploadAsync(host, png, "photo.jpg", "image/jpeg");
        var html = await UploadAsync(host, "<html><script>alert(1)</script></html>"u8.ToArray(), "page.html", "text/html");

        var file = await host.Authoring.GetAsync(new Uri($"uploads/{sha}/file", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal("image/jpeg", file.Content.Headers.ContentType?.MediaType);
        Assert.Equal(png, await file.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal("nosniff", file.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.StartsWith("sandbox", file.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("inline", file.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Contains("private", file.Headers.CacheControl?.ToString());

        // An active type is an attachment; a transform within the policy renders; one outside it doesn't.
        var active = await host.Authoring.GetAsync(new Uri($"uploads/{html}/file", UriKind.Relative), Ct);
        Assert.Equal("attachment", active.Content.Headers.ContentDisposition?.DispositionType);
        var thumb = await host.Authoring.GetAsync(new Uri($"uploads/{sha}/file?w=640&fmt=webp", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, thumb.StatusCode);
        Assert.Equal("image/webp", thumb.Content.Headers.ContentType?.MediaType);
        (await host.Authoring.GetJson($"uploads/{sha}/file?w=333")).Problem(HttpStatusCode.Forbidden, "refused", "signatureRequired");
        (await host.Authoring.GetJson($"uploads/{sha}/file?h=10")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.GetJson($"uploads/{new string('0', 64)}/file")).Problem(HttpStatusCode.NotFound, "not_found", "blob");

        // A viewer reads it (content:read); without a token, nothing.
        using var viewer = await ClientAsync(host, Viewer, "content:read");
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(new Uri($"uploads/{sha}/file", UriKind.Relative), Ct)).StatusCode);
        using var anonymous = host.CreateAuthoringClient(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(new Uri($"uploads/{sha}/file", UriKind.Relative), Ct)).StatusCode);
    }

    private static async Task<string> UploadAsync(AroniaTestHost host, byte[] bytes, string name, string mediaType)
    {
        using var form = new MultipartFormDataContent();
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
        form.Add(part, "file", name);
        var response = await host.Authoring.PostAsync(new Uri("uploads", UriKind.Relative), form, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (string)JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["blob"]!["sha256"]!;
    }
}
