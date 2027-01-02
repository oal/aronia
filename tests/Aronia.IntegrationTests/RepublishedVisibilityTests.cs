using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// What becomes public without anyone setting a visibility (docs/spec/09-security.md#visibility-m20): a page published again
/// somewhere else, a duplicate, a component that becomes a shared entry, and the migration that corrects pages stored too wide.
/// </summary>
public sealed class RepublishedVisibilityTests
{
    private static async Task<HttpClient> PublisherAsync(AroniaTestHost host) =>
        host.CreateAuthoringClient((string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = "Publisher", ["roles"] = new JsonArray("publisher"), ["scopes"] = new JsonArray("content:read", "content:write", "content:publish"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!);

    private static Dictionary<string, string?> PublisherRole() => new()
    {
        ["Aronia:Access:Roles:publisher:0"] = "content.read", ["Aronia:Access:Roles:publisher:1"] = "content.write", ["Aronia:Access:Roles:publisher:2"] = "content.publish",
    };

    private static async Task<string> PageAsync(AroniaTestHost host, string slug, string? parent, string? visibility = null)
    {
        var body = Entries.LandingPage(slug, slug, site: "main", parent: parent);
        if (visibility is not null)
        {
            body["visibility"] = new JsonArray(visibility);
        }
        return await Entries.CreateAndPublishAsync(host, body);
    }

    private static JsonObject In(string? changeset, JsonObject? body = null)
    {
        body ??= [];
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        return body;
    }

    private static async Task<string?> EffectiveAsync(AroniaTestHost host, string entry) =>
        await Database.ScalarTextAsync(host, "SELECT effective_visibility FROM aronia.entries WHERE id = $1::uuid", entry);

    private static async Task RestrictedAsync(AroniaTestHost host, string entry, string site = "main") =>
        (await host.Query.GetJson($"entries/{entry}?site={site}")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_page_taken_down_moved_and_published_again_needs_the_right_to_widen(bool inChangeset)
    {
        await using var host = await Hosts.StartAsync(PublisherRole());
        var home = await PageAsync(host, "home", null);
        var section = await PageAsync(host, "section", home, "members");
        var page = await PageAsync(host, "page", section);
        using var publisher = await PublisherAsync(host);

        (await publisher.PostJson($"entries/{page}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        var changeset = inChangeset ? (string)(await publisher.PostJson("changesets", new JsonObject { ["title"] = "Move" })).Expect(HttpStatusCode.Created).Json["id"]! : null;
        var moved = (await publisher.PostJson($"entries/{page}/move", In(changeset, new JsonObject { ["parent"] = home }))).Expect(HttpStatusCode.OK);
        if (inChangeset)
        {
            (await publisher.PatchJson($"entries/{page}", In(changeset, new JsonObject { ["set"] = new JsonObject { ["heading"] = "Again" } }))).Expect(HttpStatusCode.OK);
        }

        var publish = changeset is null ? $"entries/{page}/publish" : $"changesets/{changeset}/publish";
        (await publisher.PostJson(publish, new JsonObject())).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Equal("members", await EffectiveAsync(host, page));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid", page));

        (await host.Authoring.PostConfirmed(publish, new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal("public", await EffectiveAsync(host, page));
        (await host.Query.GetJson($"entries/{page}?site=main")).Expect(HttpStatusCode.OK);
        Assert.Contains(moved.Json["warnings"]!.AsArray(), w => (string?)w!["code"] == "publishingWidens");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_page_published_again_under_the_same_parent_and_one_that_was_never_live_need_no_right_to_widen(bool moved)
    {
        await using var host = await Hosts.StartAsync(PublisherRole());
        var home = await PageAsync(host, "home", null);
        var section = await PageAsync(host, "section", home, "members");
        var page = await PageAsync(host, "page", section);
        using var publisher = await PublisherAsync(host);

        (await publisher.PostJson($"entries/{page}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        if (moved)
        {
            (await publisher.PostJson($"entries/{page}/move", new JsonObject { ["parent"] = home })).Expect(HttpStatusCode.OK);
            (await publisher.PostJson($"entries/{page}/move", new JsonObject { ["parent"] = section })).Expect(HttpStatusCode.OK);
        }
        (await publisher.PostJson($"entries/{page}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal("members", await EffectiveAsync(host, page));
        await RestrictedAsync(host, page);

        // Nobody has read a new page anywhere, so it takes the visibility of where it is published first.
        var created = (string)(await publisher.PostJson("entries", Entries.LandingPage("new", "New", site: "main", parent: section))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await publisher.PostJson($"entries/{created}/move", new JsonObject { ["parent"] = home })).Expect(HttpStatusCode.OK);
        (await publisher.PostJson($"entries/{created}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal("public", await EffectiveAsync(host, created));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_duplicate_keeps_the_visibility_its_source_has_in_the_layer(bool inChangeset)
    {
        await using var host = await Hosts.StartAsync(PublisherRole());
        var home = await PageAsync(host, "home", null);
        // In the changeset the source is public in what is published, and members-only in the changeset alone.
        var source = await PageAsync(host, "source", home, inChangeset ? null : "members");
        var changeset = inChangeset ? await Cs.CreateAsync(host, "Duplicate") : null;
        if (inChangeset)
        {
            (await host.Authoring.PostJson($"entries/{source}/visibility", In(changeset, new JsonObject { ["visibility"] = new JsonArray("members") }))).Expect(HttpStatusCode.OK);
        }
        using var publisher = await PublisherAsync(host);

        var copy = (string)(await publisher.PostJson($"entries/{source}/duplicate", In(changeset))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await publisher.PatchJson($"entries/{copy}", In(changeset, new JsonObject { ["set"] = new JsonObject { ["slug"] = "copy" } }))).Expect(HttpStatusCode.OK);
        (await publisher.PostJson(changeset is null ? $"entries/{copy}/publish" : $"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        Assert.Equal("members", await EffectiveAsync(host, copy));
        await RestrictedAsync(host, copy);
    }

    private static JsonObject Hero(string headline) => new()
    {
        ["key"] = "s1", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = headline, ["callToAction"] = null },
    };

    [Theory]
    [InlineData("own", false)]
    [InlineData("inherited", false)]
    [InlineData("field", false)]
    [InlineData("own", true)]
    [InlineData("inherited", true)]
    [InlineData("field", true)]
    public async Task A_component_made_shared_keeps_who_could_read_it(string from, bool matched)
    {
        EditedModel.Use(m =>
        {
            if (from == "field")
            {
                EditedModel.Field(m, matched ? "form" : "article", matched ? "inputs" : "feature")["visibility"] = new JsonArray("members");
            }
            else if (from == "inherited" && matched)
            {
                // The type with a matched list is under no page: what its entries have without their own is its minimum.
                SchemaPlanTests.Type(m, "form")["visibility"] = new JsonArray("members");
            }
        });
        await using var host = await EditedModel.StartAsync(PublisherRole());
        var (author, parent) = await Entries.DocsRootAsync(host);
        if (from == "inherited" && !matched)
        {
            var section = Entries.Article("section", "Section", author, parent: parent);
            section["visibility"] = new JsonArray("members");
            parent = await Entries.CreateAndPublishAsync(host, section);
        }
        var input = new JsonObject { ["key"] = "a", ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = "A", ["name"] = "a", ["shared"] = Hero("For members") } };
        var body = matched
            ? new JsonObject { ["type"] = "form", ["locale"] = "en", ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(input) } }
            : Entries.Article("page", "Page", author, parent: parent, extra: new JsonObject { ["feature"] = Hero("For members") });
        if (from == "own")
        {
            body["visibility"] = new JsonArray("members");
        }
        var page = await Entries.CreateAsync(host, body);
        if (matched)
        {
            (await host.Authoring.PostJson($"entries/{page}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["title"] = "Skjema" } })).Expect(HttpStatusCode.Created);
        }
        using var publisher = await PublisherAsync(host);

        var extracted = (await publisher.PostJson($"entries/{page}/components/s1/extract", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json;
        var shared = (string)extracted["component"]!;
        (await publisher.PostJson($"entries/{shared}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        Assert.Equal("members", await EffectiveAsync(host, shared));
        await RestrictedAsync(host, shared, "docs");
        Assert.Contains("sharedRestricted", extracted.ToJsonString(), StringComparison.Ordinal);
        // Making it public is a right of its own.
        (await publisher.PostJson($"entries/{shared}/visibility", new JsonObject { ["visibility"] = new JsonArray("public") })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
    }

    [Fact]
    public async Task Inlining_a_restricted_shared_component_into_an_entry_more_readers_can_see_needs_content_visibility()
    {
        await using var host = await Hosts.StartAsync(PublisherRole());
        var (author, root) = await Entries.DocsRootAsync(host);
        var shared = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "hero", ["locale"] = "en", ["visibility"] = new JsonArray("members"),
            ["fields"] = new JsonObject { ["headline"] = "For members", ["callToAction"] = null },
        });
        var page = await Entries.CreateAsync(host, Entries.Article("page", "Page", author, parent: root,
            extra: new JsonObject { ["feature"] = new JsonObject { ["key"] = "s1", ["type"] = "hero", ["ref"] = shared } }));
        using var publisher = await PublisherAsync(host);

        // The page is public and the shared component is members-only: embedding its fields in the page widens it.
        (await publisher.PostJson($"entries/{page}/components/s1/inline", new JsonObject { ["locale"] = "en" }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        // Someone who may change visibility can do it.
        (await host.Authoring.PostJson($"entries/{page}/components/s1/inline", new JsonObject { ["locale"] = "en" }))
            .Expect(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inlining_a_restricted_shared_component_into_a_page_last_live_as_public_needs_content_visibility(bool inChangeset)
    {
        await using var host = await Hosts.StartAsync(PublisherRole());
        var (author, root) = await Entries.DocsRootAsync(host);
        var section = Entries.Article("section", "Section", author, parent: root);
        section["visibility"] = new JsonArray("members");
        var sectionId = await Entries.CreateAndPublishAsync(host, section);
        var shared = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "hero", ["locale"] = "en", ["visibility"] = new JsonArray("members"),
            ["fields"] = new JsonObject { ["headline"] = "For members", ["callToAction"] = null },
        });
        var page = await Entries.CreateAndPublishAsync(host, Entries.Article("page", "Page", author, parent: root));
        using var publisher = await PublisherAsync(host);
        var changeset = inChangeset ? (string)(await publisher.PostJson("changesets", new JsonObject { ["title"] = "Move" })).Expect(HttpStatusCode.Created).Json["id"]! : null;
        (await publisher.PatchJson($"entries/{page}", In(changeset, new JsonObject
        {
            ["set"] = new JsonObject { ["feature"] = new JsonObject { ["key"] = "s1", ["type"] = "hero", ["ref"] = shared } },
        }))).Expect(HttpStatusCode.OK);
        if (inChangeset)
        {
            (await publisher.PostJson($"entries/{page}/move", In(changeset, new JsonObject { ["parent"] = sectionId }))).Expect(HttpStatusCode.OK);
        }
        else
        {
            (await publisher.PostJson($"entries/{page}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
            (await publisher.PostJson($"entries/{page}/move", new JsonObject { ["parent"] = sectionId })).Expect(HttpStatusCode.OK);
        }

        // The page's last live visibility stays public: moving it under a members section in a draft or a changeset
        // doesn't let someone without content.visibility inline the members-only component into it.
        (await publisher.PostJson($"entries/{page}/components/s1/inline", In(changeset, new JsonObject { ["locale"] = "en" })))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("members", true)]
    public async Task Inlining_a_restricted_shared_component_into_a_never_live_entry_counts_only_its_own_visibility(string? own, bool allowed)
    {
        await using var host = await Hosts.StartAsync(PublisherRole());
        var (author, root) = await Entries.DocsRootAsync(host);
        var section = Entries.Article("section", "Section", author, parent: root);
        section["visibility"] = new JsonArray("members");
        var sectionId = await Entries.CreateAndPublishAsync(host, section);
        var shared = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "hero", ["locale"] = "en", ["visibility"] = new JsonArray("members"),
            ["fields"] = new JsonObject { ["headline"] = "For members", ["callToAction"] = null },
        });
        var body = Entries.Article("page", "Page", author, parent: sectionId,
            extra: new JsonObject { ["feature"] = new JsonObject { ["key"] = "s1", ["type"] = "hero", ["ref"] = shared } });
        if (own is not null)
        {
            body["visibility"] = new JsonArray(own);
        }
        var page = await Entries.CreateAsync(host, body);
        using var publisher = await PublisherAsync(host);

        // A never-live page can be moved to a public parent before its first publish without asking for anything, so
        // the inherited members visibility doesn't make it narrower than the shared component.
        var inline = await publisher.PostJson($"entries/{page}/components/s1/inline", new JsonObject { ["locale"] = "en" });
        if (allowed)
        {
            inline.Expect(HttpStatusCode.OK);
        }
        else
        {
            inline.Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        }
    }

    [Fact]
    public async Task Extracting_a_component_from_a_page_taken_down_and_moved_to_a_public_parent_keeps_its_readers()
    {
        await using var host = await Hosts.StartAsync(PublisherRole());
        var (author, root) = await Entries.DocsRootAsync(host);
        var section = Entries.Article("section", "Section", author, parent: root);
        section["visibility"] = new JsonArray("members");
        var sectionId = await Entries.CreateAndPublishAsync(host, section);
        var page = await Entries.CreateAndPublishAsync(host, Entries.Article("page", "Page", author, parent: sectionId,
            extra: new JsonObject { ["feature"] = Hero("For members") }));
        using var publisher = await PublisherAsync(host);

        (await publisher.PostJson($"entries/{page}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        (await publisher.PostJson($"entries/{page}/move", new JsonObject { ["parent"] = root })).Expect(HttpStatusCode.OK);
        var extracted = (await publisher.PostJson($"entries/{page}/components/s1/extract", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json;
        var shared = (string)extracted["component"]!;
        (await publisher.PostJson($"entries/{shared}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        Assert.Equal("members", await EffectiveAsync(host, shared));
        await RestrictedAsync(host, shared, "docs");
        (await publisher.PostJson($"entries/{shared}/visibility", new JsonObject { ["visibility"] = new JsonArray("public") }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_duplicate_of_a_page_that_inherits_a_restriction_keeps_it_under_a_public_parent(bool inChangeset)
    {
        await using var host = await Hosts.StartAsync(PublisherRole());
        var home = await PageAsync(host, "home", null);
        var section = await PageAsync(host, "section", home, "members");
        var source = await PageAsync(host, "source", section);
        using var publisher = await PublisherAsync(host);

        var changeset = inChangeset ? (string)(await publisher.PostJson("changesets", new JsonObject { ["title"] = "Copy" })).Expect(HttpStatusCode.Created).Json["id"]! : null;
        var copy = (string)(await publisher.PostJson($"entries/{source}/duplicate", In(changeset))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await publisher.PatchJson($"entries/{copy}", In(changeset, new JsonObject { ["set"] = new JsonObject { ["slug"] = "copy" } }))).Expect(HttpStatusCode.OK);
        (await publisher.PostJson($"entries/{copy}/move", In(changeset, new JsonObject { ["parent"] = home }))).Expect(HttpStatusCode.OK);
        (await publisher.PostJson(changeset is null ? $"entries/{copy}/publish" : $"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        Assert.Equal("members", await EffectiveAsync(host, copy));
        await RestrictedAsync(host, copy);
    }

    [Fact]
    public async Task A_duplicate_of_a_page_with_two_readers_its_own_visibility_cant_name_is_not_made()
    {
        await using var host = await Hosts.StartAsync(PublisherRole());
        var home = await PageAsync(host, "home", null);
        var section = await PageAsync(host, "section", home, "members");
        var body = Entries.LandingPage("source", "Source", site: "main", parent: section);
        body["visibility"] = new JsonArray("staff");
        var source = await Entries.CreateAndPublishAsync(host, body);
        using var publisher = await PublisherAsync(host);

        (await publisher.PostJson($"entries/{source}/duplicate", new JsonObject())).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
    }

    [Theory]
    [InlineData("nobody")]
    [InlineData("staff")]
    public async Task A_component_whose_readers_an_own_visibility_cant_name_is_not_made_shared(string field)
    {
        EditedModel.Use(m => EditedModel.Field(m, "article", "feature")["visibility"] = new JsonArray(field));
        await using var host = await EditedModel.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var body = Entries.Article("page", "Page", author, parent: root, extra: new JsonObject { ["feature"] = Hero("Both") });
        body["visibility"] = new JsonArray("members");
        var page = await Entries.CreateAsync(host, body);
        var before = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries");

        (await host.Authoring.PostJson($"entries/{page}/components/s1/extract", new JsonObject { ["locale"] = "en" })).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
        Assert.Equal(before, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));
    }

    [Fact]
    public async Task The_migration_narrows_live_pages_stored_wider_than_their_chain_and_nothing_else()
    {
        // A type with a minimum, so the migration reads the applied model too.
        EditedModel.Use(m => SchemaPlanTests.Type(m, "legalPage")["visibility"] = new JsonArray("staff", "members"));
        await using var host = await EditedModel.StartAsync();
        var home = await PageAsync(host, "home", null);
        var section = await PageAsync(host, "section", home, "members");
        var wide = await PageAsync(host, "wide", section);
        var below = await PageAsync(host, "below", wide, "staff");
        var signedIn = await PageAsync(host, "signed-in", section, "signedIn");
        var narrower = await PageAsync(host, "narrower", home);
        var gone = await PageAsync(host, "gone", section);
        (await host.Authoring.PostJson($"entries/{gone}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        var draft = await Entries.CreateAsync(host, Entries.LandingPage("draft", "Draft", site: "main", parent: section));
        var legalBody = Entries.LandingPage("legal", "Legal", site: "main", parent: home);
        legalBody["type"] = "legalPage";
        legalBody["fields"] = new JsonObject { ["slug"] = "legal", ["heading"] = "Legal" };
        var legal = await Entries.CreateAndPublishAsync(host, legalBody);
        await host.WaitForEventsAsync(TestContext.Current.CancellationToken);
        var right = new Dictionary<string, string?>();
        foreach (var id in new[] { home, section, wide, below, signedIn, draft, legal })
        {
            right[id] = await EffectiveAsync(host, id);
        }
        Assert.Equal("members&staff", right[below]);
        Assert.Equal("members", right[signedIn]);
        Assert.Equal("members|staff", right[legal]);

        // As publishing a moved page again could leave them.
        foreach (var (id, stored) in new[] { (wide, "public"), (below, "staff"), (signedIn, "signedIn"), (legal, "public"), (narrower, "staff"), (gone, "public") })
        {
            await Database.ExecuteAsync(host, $"UPDATE aronia.entries SET effective_visibility = '{stored}' WHERE id = $1::uuid", id);
            await Database.ExecuteAsync(host, $"UPDATE aronia.published_documents SET visibility = '{stored}' WHERE entry_id = $1::uuid", id);
            await Database.ExecuteAsync(host, $"UPDATE aronia.search_documents SET visibility = '{stored}' WHERE entry_id = $1::uuid", id);
        }
        (await host.Query.GetJson($"entries/{wide}?site=main")).Expect(HttpStatusCode.OK);
        var others = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts");

        for (var run = 0; run < 2; run++)
        {
            await using (var database = await TestDb.OpenAsync(host))
            {
                const string name = "_live_page_visibility";
                await database.ExecuteAsync(database.Of(
                    "SET search_path TO aronia; " + Postgres.Migrator.Migrations.Single(m => m.Name.EndsWith(name, StringComparison.Ordinal)).Sql,
                    Sqlite.Migration.All.Single(m => m.Name.EndsWith(name, StringComparison.Ordinal)).Sql));
            }
            foreach (var (id, effective) in right)
            {
                Assert.Equal(effective, await EffectiveAsync(host, id));
            }
            Assert.Equal("staff", await EffectiveAsync(host, narrower));
            Assert.Equal("public", await EffectiveAsync(host, gone));
            Assert.Equal(0, await Database.ScalarAsync(host,
                "SELECT count(*) FROM aronia.published_documents d JOIN aronia.entries e ON e.id = d.entry_id WHERE d.visibility <> e.effective_visibility"));
            Assert.Equal(0, await Database.ScalarAsync(host,
                "SELECT count(*) FROM aronia.search_documents d JOIN aronia.entries e ON e.id = d.entry_id WHERE d.visibility <> e.effective_visibility"));
            Assert.Equal(others, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts"));
            await RestrictedAsync(host, wide);
        }
    }
}
