using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>The M2-D review findings: anchor collisions, anchor cache tags, indexed resolve, redirects that outlive anchors and mounts.</summary>
public sealed class RouteFixTests
{
    private static Task<string> CategoryAsync(AroniaTestHost host, string slug) =>
        Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = slug, ["slug"] = slug } });

    private static JsonObject Product(string slug, string category) =>
        new() { ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["name"] = slug, ["category"] = category } };

    private static Task<Reply> SetAsync(AroniaTestHost host, string entry, JsonObject set, string? changeset = null)
    {
        var body = new JsonObject { ["set"] = set };
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        return host.Authoring.PatchJson($"entries/{entry}", body);
    }

    [Fact]
    public async Task Two_categories_cant_give_their_products_one_prefix()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var cycles = await CategoryAsync(host, "cycles");
        var first = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        await Entries.CreateAndPublishAsync(host, Product("roadster", cycles));

        (await SetAsync(host, cycles, new JsonObject { ["slug"] = "bikes" })).Expect(HttpStatusCode.OK);
        var refused = (await host.Authoring.PostJson($"entries/{cycles}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal(bikes, (string?)refused["conflictingEntry"]);
        Assert.Equal("/products/bikes", (string?)refused["path"]);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'anchor' AND path = '/products/bikes'"));
        Assert.Equal(first, await Routes.EntryAtAsync(host, "/products/bikes/roadster"));

        // Swapping the two slugs in one changeset is fine: neither prefix is taken afterwards.
        var cs = await Cs.CreateAsync(host);
        (await SetAsync(host, bikes, new JsonObject { ["slug"] = "cycles" }, cs)).Expect(HttpStatusCode.OK);
        (await SetAsync(host, cycles, new JsonObject { ["slug"] = "bikes" }, cs)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(first, await Routes.EntryAtAsync(host, "/products/cycles/roadster"));
    }

    [Fact]
    public async Task A_product_cant_hang_off_a_prefix_another_category_holds()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var empty = await CategoryAsync(host, "spare");
        await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));

        // A category without products has no prefix yet, so its slug can match another's.
        (await SetAsync(host, empty, new JsonObject { ["slug"] = "bikes" })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, empty);

        var product = await Entries.CreateAsync(host, Product("tourer", empty));
        var refused = (await host.Authoring.PostJson($"entries/{product}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal(bikes, (string?)refused["conflictingEntry"]);
    }

    [Fact]
    public async Task A_tree_page_published_where_an_anchor_move_puts_a_product_is_refused()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var products = await Routes.PageAsync(host, "products", root);
        var gear = await Routes.PageAsync(host, "gear", products);
        var bikes = await CategoryAsync(host, "bikes");
        var roadster = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));

        var cs = await Cs.CreateAsync(host);
        (await SetAsync(host, bikes, new JsonObject { ["slug"] = "gear" }, cs)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson("entries", Entries.LandingPage("roadster", site: "main", parent: gear).With("changeset", cs))).Expect(HttpStatusCode.Created);
        var refused = (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal("/products/gear/roadster", (string?)refused["path"]);
        Assert.Equal(roadster, (string?)refused["entry"]);
    }

    [Fact]
    public async Task An_anchor_move_tags_the_pages_below_it_and_the_pages_linking_to_them()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var bikes = await CategoryAsync(host, "bikes");
        var product = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        var anchor = await AnchorIdAsync(host, bikes);
        var tag = $"a:{anchor}";

        var resolved = (await Routes.ResolveAsync(host, "/products/bikes/roadster")).Expect(HttpStatusCode.OK);
        Assert.Contains(tag, resolved.Header("Cache-Tag")!.Split(','));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("links", site: "main", parent: root, extra: new JsonObject
        {
            ["body"] = JsonNode.Parse("""{"type":"doc","attrs":{"schemaVersion":1},"content":[{"type":"paragraph","content":[{"type":"text","text":"Bike","marks":[{"type":"link","attrs":{"kind":"internal","ref":"ID"}}]}]}]}""".Replace("ID", product, StringComparison.Ordinal)),
        }));
        Assert.Contains(tag, (await Routes.ResolveAsync(host, "/links")).Expect(HttpStatusCode.OK).Header("Cache-Tag")!.Split(','));

        (await SetAsync(host, bikes, new JsonObject { ["slug"] = "cycles" })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, bikes);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE type = 'entry.published' AND entry_id = $1::uuid AND $2 = ANY(cache_tags)", bikes, tag));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE type = 'entry.published' AND entry_id = $1::uuid AND $2 = ANY(cache_tags) " +
            "AND position = (SELECT max(position) FROM aronia.events WHERE type = 'entry.published' AND entry_id = $1::uuid)", bikes, "x:main"));
    }

    [Fact]
    public async Task Resolve_matches_anchors_and_prefix_redirects_through_indexes()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres's query plans (SQLite's: ListingTests.An_address_is_found_by_its_path_and_the_paths_above_it).");
        await using var host = await Routes.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(ct);
        await using (var setup = new NpgsqlCommand("SET search_path TO aronia; SET enable_seqscan = off", connection))
        {
            await setup.ExecuteNonQueryAsync(ct);
        }
        var path = "/products/bikes/roadster";
        var prefixes = Content.RoutePaths.Prefixes(path);
        Assert.Equal(["/", "/products", "/products/bikes"], prefixes);

        foreach (var (sql, args) in new (string, object[])[]
        {
            (Postgres.PostgresContentStore.HoldersSql, ["main", "en", path, "canonical", prefixes]),
            (Postgres.PostgresQueryStore.RedirectSql, ["main", "en", path, DateTimeOffset.UtcNow, prefixes]),
        })
        {
            await using var explain = new NpgsqlCommand("EXPLAIN " + sql, connection);
            foreach (var arg in args)
            {
                explain.Parameters.Add(new NpgsqlParameter { Value = arg });
            }
            var plan = new List<string>();
            await using (var reader = await explain.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    plan.Add(reader.GetString(0));
                }
            }
            Assert.DoesNotContain(plan, line => line.Contains("Seq Scan on routes", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Pages_drafted_under_a_parent_are_found_through_an_index()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres's query plans (SQLite's: ListingTests.Pages_drafted_under_a_parent_are_found_through_an_index).");
        await using var host = await Routes.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(ct);
        await using (var setup = new NpgsqlCommand("SET search_path TO aronia; SET enable_seqscan = off", connection))
        {
            await setup.ExecuteNonQueryAsync(ct);
        }
        await using var explain = new NpgsqlCommand("EXPLAIN " + Postgres.PostgresContentStore.DraftedChildrenSql, connection);
        explain.Parameters.Add(new NpgsqlParameter { Value = new[] { Guid.NewGuid().ToString(), Guid.NewGuid().ToString() } });
        var plan = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                plan.Add(reader.GetString(0));
            }
        }
        Assert.Contains(plan, line => line.Contains("draft_documents_parent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Old_prefixes_keep_redirecting_after_their_anchor_empties()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var product = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await SetAsync(host, bikes, new JsonObject { ["slug"] = "cycles" })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, bikes);
        Assert.Equal(("/products/cycles/roadster", 301), await Routes.RedirectAsync(host, "/products/bikes/roadster"));

        // The product leaves for another category: the bikes prefix has nothing below it any more.
        var scooters = await CategoryAsync(host, "scooters");
        (await SetAsync(host, product, new JsonObject { ["category"] = scooters })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, product);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'anchor' AND anchor_entry_id = $1::uuid", bikes));

        // Its oldest URL still leads to the product, by a redirect of its own; the prefix's leads to the prefix's last path.
        Assert.Equal(("/products/scooters/roadster", 301), await Routes.RedirectAsync(host, "/products/bikes/roadster"));
        Assert.Equal(("/products/cycles/other", 301), await Routes.RedirectAsync(host, "/products/bikes/other"));
        Assert.Equal(("/products/scooters/roadster", 301), await Routes.RedirectAsync(host, "/products/cycles/roadster"));
    }

    [Fact]
    public async Task A_mount_moved_below_its_old_path_doesnt_redirect_its_own_paths()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var archive = await Routes.PageAsync(host, "archive", news);
        var settings = await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("hello"));

        (await SetAsync(host, settings, new JsonObject { ["newsPage"] = archive })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, settings);
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/news/archive/2027/hello"));
        Assert.Equal(("/news/archive/2027/hello", 301), await Routes.RedirectAsync(host, "/news/2027/hello"));
        // A miss below the new mount is a miss, not /news/archive/archive/2027/missing.
        (await Routes.ResolveAsync(host, "/news/archive/2027/missing")).Problem(HttpStatusCode.NotFound, "not_found", "route");
    }

    [Fact]
    public async Task Two_manual_redirects_from_one_path_are_refused()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var about = await Routes.PageAsync(host, "about", root);
        static JsonObject Redirect(string from, string to) => new()
        {
            ["type"] = "redirect",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["from"] = from, ["to"] = new JsonObject { ["kind"] = "internal", ["ref"] = to } },
        };
        var first = await Entries.CreateAndPublishAsync(host, Redirect("/old", about));
        var second = await Entries.CreateAsync(host, Redirect("/old", root));
        var refused = (await host.Authoring.PostJson($"entries/{second}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal(first, (string?)refused["conflictingEntry"]);
        // A prefix redirect from the same path is a different redirect.
        await Entries.CreateAndPublishAsync(host, Redirect("/old/*", root));
    }

    [Fact]
    public async Task A_manual_redirect_to_a_page_live_only_in_a_fallback_locale_resolves_there()
    {
        await using var host = await Routes.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        var redirect = new JsonObject
        {
            ["type"] = "redirect",
            ["site"] = "docs",
            ["fields"] = new JsonObject { ["from"] = "/nb/gammel", ["to"] = new JsonObject { ["kind"] = "internal", ["ref"] = root } },
        };
        await Entries.CreateAndPublishAsync(host, redirect);
        Assert.Equal(("/en", 301), await Routes.RedirectAsync(host, "/nb/gammel", "docs"));
    }

    [Fact]
    public async Task A_manual_redirect_to_a_page_live_only_in_the_paths_locale_publishes_and_holds_it()
    {
        await using var host = await Routes.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Hjem" } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        var target = await Entries.CreateAsync(host, Entries.Article("norsk", "Norsk", author, parent: root));
        (await host.Authoring.PostJson($"entries/{target}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{target}/publish")).Expect(HttpStatusCode.OK);

        string Redirect(string from) => $$"""
            {
              "type": "redirect", "site": "docs",
              "fields": { "from": "{{from}}", "to": { "kind": "internal", "ref": "{{target}}" } }
            }
            """;
        var redirect = await Entries.CreateAndPublishAsync(host, JsonNode.Parse(Redirect("/nb/gammel"))!.AsObject());
        Assert.Equal(("/nb/norsk", 301), await Routes.RedirectAsync(host, "/nb/gammel", "docs"));

        // The target can leave the default locale while it is still live in the redirect's locale.
        (await host.Authoring.PostJson($"entries/{target}/unpublish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        Assert.Equal(("/nb/norsk", 301), await Routes.RedirectAsync(host, "/nb/gammel", "docs"));

        // Unpublishing it in the redirect's locale breaks the required reference.
        var refused = (await host.Authoring.PostJson($"entries/{target}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
        Assert.Contains(redirect, refused.ToJsonString(), StringComparison.Ordinal);

        // A redirect in en to the same target is refused: en's chain doesn't reach nb.
        var inEn = await Entries.CreateAsync(host, JsonNode.Parse(Redirect("/en/gammel"))!.AsObject());
        var problem = (await host.Authoring.PostJson($"entries/{inEn}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive");
        Assert.Contains("/fields/to", problem.ToJsonString(), StringComparison.Ordinal);
    }

    /// <summary>The docs site's root, live in en and nb.</summary>
    private static async Task<(string Author, string Root)> DocsInBothLocalesAsync(AroniaTestHost host)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        await Routes.PublishAsync(host, root);
        return (author, root);
    }

    private static async Task<string> ArticleInBothLocalesAsync(AroniaTestHost host, string slug, string author, string root)
    {
        var id = await Entries.CreateAsync(host, Entries.Article(slug, slug, author, parent: root));
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        await Routes.PublishAsync(host, id);
        return id;
    }

    private static JsonObject DocsRedirect(string from, string to) => new()
    {
        ["type"] = "redirect",
        ["site"] = "docs",
        ["fields"] = new JsonObject { ["from"] = from, ["to"] = new JsonObject { ["kind"] = "internal", ["ref"] = to } },
    };

    private static Task<Reply> UnpublishAsync(AroniaTestHost host, string entry, string locale, string? changeset = null) =>
        host.Authoring.PostJson($"entries/{entry}/unpublish", new JsonObject { ["locales"] = new JsonArray(locale) }.With("changeset", changeset));

    [Fact]
    public async Task A_manual_redirect_holds_its_target_in_the_last_locale_of_the_paths_chain()
    {
        await using var host = await Routes.StartAsync();
        var (author, root) = await DocsInBothLocalesAsync(host);
        var target = await ArticleInBothLocalesAsync(host, "guide", author, root);
        await Entries.CreateAndPublishAsync(host, DocsRedirect("/nb/gammel", target));

        // nb falls back to en, so the target may leave nb; then it can't leave en or be deleted.
        (await UnpublishAsync(host, target, "nb")).Expect(HttpStatusCode.OK);
        Assert.Equal(("/en/guide", 301), await Routes.RedirectAsync(host, "/nb/gammel", "docs"));
        (await UnpublishAsync(host, target, "en")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
        (await host.Authoring.PostJson($"entries/{target}/delete")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
    }

    [Fact]
    public async Task A_manual_redirect_changed_with_its_target_is_checked_in_the_locale_it_moves_to()
    {
        await using var host = await Routes.StartAsync();
        var (author, root) = await DocsInBothLocalesAsync(host);
        var target = await ArticleInBothLocalesAsync(host, "guide", author, root);
        var redirect = await Entries.CreateAndPublishAsync(host, DocsRedirect("/en/old", target));
        (await UnpublishAsync(host, target, "en")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");

        // Moved to nb's URLs in the publish that takes the target down in en.
        var toNb = await Cs.CreateAsync(host);
        (await SetAsync(host, redirect, new JsonObject { ["from"] = "/nb/gammel" }, toNb)).Expect(HttpStatusCode.OK);
        (await UnpublishAsync(host, target, "en", toNb)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"changesets/{toNb}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal(("/nb/guide", 301), await Routes.RedirectAsync(host, "/nb/gammel", "docs"));

        // Back among en's URLs, whose chain no longer reaches the target.
        (await SetAsync(host, redirect, new JsonObject { ["from"] = "/en/old" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{redirect}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive");
    }

    [Fact]
    public async Task A_scheduled_redirect_guards_its_target_in_the_paths_locale()
    {
        await using var host = await Routes.StartAsync();
        var (author, root) = await DocsInBothLocalesAsync(host);
        var target = await ArticleInBothLocalesAsync(host, "guide", author, root);
        var other = await ArticleInBothLocalesAsync(host, "other", author, root);
        var changeset = await Cs.CreateAsync(host, "Launch");
        await Entries.CreateAsync(host, DocsRedirect("/nb/gammel", target).With("changeset", changeset));
        (await host.Authoring.PostJson($"entries/{other}/unpublish", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);

        // The redirect going live needs the target in nb's chain, not in en: it may leave en, and then not nb.
        (await UnpublishAsync(host, target, "en")).Expect(HttpStatusCode.OK);
        var refused = (await UnpublishAsync(host, target, "nb")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled");
        Assert.Equal("requiredRefNotLive", (string?)refused["cause"]!["reason"]);

        // The other way: a redirect published now to a page the changeset takes down.
        var late = await Entries.CreateAsync(host, DocsRedirect("/nb/annet", other));
        refused = (await host.Authoring.PostJson($"entries/{late}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled");
        Assert.Equal("referenced", (string?)refused["cause"]!["reason"]);
    }

    /// <summary>The site's redirects are read once per validation, not again for each page that leaves a locale.</summary>
    [Fact]
    public async Task Taking_down_many_redirected_pages_in_a_locale_reads_the_redirects_once()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; what is read and written is decided in the core, for both storages.");
        await using var host = await Routes.StartAsync();
        var (author, root) = await DocsInBothLocalesAsync(host);
        var extra = new Dictionary<int, long>();
        foreach (var size in new[] { 2, 8 })
        {
            // The same pages without and with a redirect to each.
            var trips = new List<long>();
            foreach (var redirected in new[] { false, true })
            {
                var changeset = await Cs.CreateAsync(host);
                for (var i = 0; i < size; i++)
                {
                    var page = await ArticleInBothLocalesAsync(host, $"page-{size}-{i}-{redirected}".ToLowerInvariant(), author, root);
                    if (redirected)
                    {
                        await Entries.CreateAndPublishAsync(host, DocsRedirect($"/nb/old-{size}-{i}", page));
                    }
                    (await UnpublishAsync(host, page, "en", changeset)).Expect(HttpStatusCode.OK);
                }
                trips.Add(await DerivedDraftRouteTests.RoundTripsAsync(host, async () =>
                    (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK)));
            }
            extra[size] = trips[1] - trips[0];
        }
        // One read more for each page: where its referrers are live.
        Assert.Equal(6, extra[8] - extra[2]);
    }

    [Fact]
    public async Task A_mount_move_waits_for_the_locks_of_drafted_pages_below_it()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var blog = await Routes.PageAsync(host, "blog", root);
        var settings = await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("hello"));
        var cs = await Cs.CreateAsync(host);
        (await SetAsync(host, story, new JsonObject { ["heading"] = "Drafted" }, cs)).Expect(HttpStatusCode.OK);
        (await SetAsync(host, settings, new JsonObject { ["newsPage"] = blog })).Expect(HttpStatusCode.OK);

        // Another transaction holds the drafted story's lock: the publish that moves its mount must wait for it.
        var storage = host.Services.GetRequiredService<IStorage>();
        var holder = await storage.BeginAsync(CancellationToken.None);
        await holder.Content.LockEntryAsync(Guid.Parse(story), CancellationToken.None);
        var publish = host.Authoring.PostJson($"entries/{settings}/publish");
        var first = await Task.WhenAny(publish, Task.Delay(TimeSpan.FromMilliseconds(800), TestContext.Current.CancellationToken));
        Assert.NotSame(publish, first);
        await holder.RollbackAsync(CancellationToken.None);
        await holder.DisposeAsync();
        (await publish).Expect(HttpStatusCode.OK);
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/blog/2027/hello"));
    }

    [Fact]
    public async Task A_deep_subtree_moves_in_one_publish_and_a_collision_deep_inside_is_named()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var docs = await Routes.PageAsync(host, "docs", root);
        var parent = docs;
        var chain = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            parent = await Routes.PageAsync(host, $"level{i}", parent);
            chain.Add(parent);
        }
        var guide = await Routes.PageAsync(host, "guide", root);
        // The deepest page's path under /guide is taken by a page of its own.
        var taken = guide;
        for (var i = 0; i < 12; i++)
        {
            taken = await Routes.PageAsync(host, $"level{i}", taken);
        }
        (await Routes.SlugAsync(host, guide, "manual")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, guide);

        (await Routes.SlugAsync(host, docs, "manual")).Expect(HttpStatusCode.OK);
        var refused = (await host.Authoring.PostJson($"entries/{docs}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.NotNull((string?)refused["conflictingEntry"]);

        (await Routes.SlugAsync(host, docs, "reference")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, docs);
        Assert.Equal(chain[^1], await Routes.EntryAtAsync(host, "/reference/" + string.Join('/', Enumerable.Range(0, 12).Select(i => $"level{i}"))));
    }

    [Fact]
    public async Task A_page_below_two_pages_that_move_in_one_publish_follows_the_nearer_one()
    {
        // #263: the page below the nearer moved page followed the farther rename when the ancestor was written first,
        // and kept a path that was never its own. The ids fix the ancestor's place before the nearer page's.
        await using var host = await Routes.StartAsync();
        static JsonObject Page(string slug, string id, string? parent = null)
        {
            var body = Entries.LandingPage(slug, site: "main", parent: parent);
            body["id"] = id;
            return body;
        }
        const string Root = "0195f3a2-0000-7000-8000-000000000000";
        const string Section = "0195f3a2-0000-7000-8000-000000000001";
        const string Moved = "0195f3a2-0000-7000-8000-000000000002";
        const string Deep = "0195f3a2-0000-7000-8000-000000000003";
        const string Deeper = "0195f3a2-0000-7000-8000-000000000004";
        var root = await Entries.CreateAndPublishAsync(host, Page("home", Root));
        var section = await Entries.CreateAndPublishAsync(host, Page("c", Section, root));
        var moved = await Entries.CreateAndPublishAsync(host, Page("c", Moved, section));
        var deep = await Entries.CreateAndPublishAsync(host, Page("news", Deep, moved));
        var deeper = await Entries.CreateAndPublishAsync(host, Page("deep", Deeper, deep));
        var cs = await Cs.CreateAsync(host);
        (await Routes.SlugAsync(host, section, "a", cs)).Expect(HttpStatusCode.OK);
        (await Routes.MoveAsync(host, moved, new JsonObject { ["parent"] = root, ["changeset"] = cs })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal(section, await Routes.EntryAtAsync(host, "/a"));
        Assert.Equal(moved, await Routes.EntryAtAsync(host, "/c"));
        Assert.Equal(deep, await Routes.EntryAtAsync(host, "/c/news"));
        Assert.Equal(deeper, await Routes.EntryAtAsync(host, "/c/news/deep"));
        Assert.Equal(("/c/news", 301), await Routes.RedirectAsync(host, "/c/c/news"));
        Assert.Equal(("/c/news/deep", 301), await Routes.RedirectAsync(host, "/c/c/news/deep"));
        Assert.Equal("/c/news", await Database.ScalarTextAsync(host,
            "SELECT doc->'sys'->>'url' FROM aronia.published_documents WHERE entry_id = $1 AND site_id = 'main' AND locale = 'en'", Guid.Parse(deep)));
        Assert.Equal("/c/news/deep", await Database.ScalarTextAsync(host,
            "SELECT doc->'sys'->>'url' FROM aronia.published_documents WHERE entry_id = $1 AND site_id = 'main' AND locale = 'en'", Guid.Parse(deeper)));

        // The nearer page's event names its two descendants and its tags carry them; the farther page's event names neither.
        var movedPayload = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT payload::text FROM aronia.events WHERE entry_id = $1 AND type IN ('entry.published', 'entry.moved') ORDER BY position DESC LIMIT 1",
            Guid.Parse(moved)))!)!;
        Assert.Equal([Guid.Parse(deep), Guid.Parse(deeper)], movedPayload["moved"]!.AsArray().Select(m => Guid.Parse((string)m!)).Order());
        var sectionPayload = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT payload::text FROM aronia.events WHERE entry_id = $1 AND type IN ('entry.published', 'entry.moved') ORDER BY position DESC LIMIT 1",
            Guid.Parse(section)))!)!;
        Assert.Empty(sectionPayload["moved"]!.AsArray());
        foreach (var descendant in new[] { deep, deeper })
        {
            Assert.Equal(1, await Database.ScalarAsync(host,
                "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND type IN ('entry.published', 'entry.moved') AND $2 = ANY(cache_tags)",
                Guid.Parse(moved), $"e:{descendant}"));
        }
    }

    [Fact]
    public async Task Descendants_that_swap_paths_in_one_publish_leave_no_redirect_where_a_page_is()
    {
        // Two sections swap, each with a page of the same slug that isn't in the changeset, and a page of one leaves a path
        // the other section's page takes. Whichever is written first, a path a page holds has no redirect from history.
        await using var host = await Routes.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var first = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("one", site: "main", parent: root));
        var second = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("two", site: "main", parent: root));
        var firstPage = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("page", site: "main", parent: first));
        var secondPage = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("page", site: "main", parent: second));
        var leaving = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("left", site: "main", parent: first));
        var taking = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("left", site: "main", parent: second));
        var cs = await Cs.CreateAsync(host);
        (await Routes.SlugAsync(host, first, "two", cs)).Expect(HttpStatusCode.OK);
        (await Routes.SlugAsync(host, second, "one", cs)).Expect(HttpStatusCode.OK);
        (await Routes.MoveAsync(host, leaving, new JsonObject { ["parent"] = root, ["changeset"] = cs })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal(secondPage, await Routes.EntryAtAsync(host, "/one/page"));
        Assert.Equal(firstPage, await Routes.EntryAtAsync(host, "/two/page"));
        Assert.Equal(taking, await Routes.EntryAtAsync(host, "/one/left"));
        Assert.Equal(leaving, await Routes.EntryAtAsync(host, "/left"));
        Assert.Equal(("/one/left", 301), await Routes.RedirectAsync(host, "/two/left"));
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.routes x JOIN aronia.routes c ON c.site_id = x.site_id AND c.locale = x.locale AND c.path = x.path " +
            "WHERE x.kind = 'redirect' AND c.kind = 'canonical' AND c.anchor_route_id IS NULL"));
    }

    [Fact]
    public async Task A_keyed_singleton_can_be_deleted_and_its_key_used_again()
    {
        await using var host = await Routes.StartAsync();
        JsonObject Menu(string key) => new() { ["type"] = "menu", ["site"] = "main", ["fields"] = new JsonObject { ["key"] = key } };
        var footer = await Entries.CreateAndPublishAsync(host, Menu("footer"));
        (await host.Authoring.PostJson($"entries/{footer}/delete")).Expect(HttpStatusCode.OK);
        (await host.Authoring.GetJson("singletons/menu?site=main&key=footer")).Problem(HttpStatusCode.NotFound, "not_found", "singleton");

        var replacement = await Entries.CreateAndPublishAsync(host, Menu("footer"));
        Assert.Equal(replacement, (string?)(await host.Authoring.GetJson("singletons/menu?site=main&key=footer")).Json["id"]);
        // The deleted one can't come back while another holds its key.
        (await host.Authoring.PostJson($"entries/{footer}/restore")).Problem(HttpStatusCode.Conflict, "conflict", "singletonExists");
    }

    private static async Task<Guid> AnchorIdAsync(AroniaTestHost host, string anchorEntry)
    {
        await using var connection = await TestDb.OpenAsync(host);
        return (await connection.IdAsync("SELECT id FROM aronia.routes WHERE kind = 'anchor' AND anchor_entry_id = $1::uuid", anchorEntry))!.Value;
    }
}
