using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>The rest of the content model's kinds and rules (M2-C), and fixes from the M2-A review.</summary>
public sealed class CompleteModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Doc(params JsonNode[] blocks) => new()
    {
        ["type"] = "doc",
        ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
        ["content"] = new JsonArray(blocks),
    };

    private static JsonObject Paragraph(string text) => new()
    {
        ["type"] = "paragraph",
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
    };

    private static JsonObject ComponentNode(string type, JsonObject fields, string? key = null)
    {
        var attrs = new JsonObject { ["componentType"] = type, ["fields"] = fields };
        if (key is not null)
        {
            attrs["key"] = key;
        }
        return new JsonObject { ["type"] = "component", ["attrs"] = attrs };
    }

    private static Task<Reply> Patch(AroniaTestHost host, string entry, JsonObject set, string? locale = null)
    {
        var body = new JsonObject { ["set"] = set };
        if (locale is not null)
        {
            body["locale"] = locale;
        }
        return host.Authoring.PatchJson($"entries/{entry}", body);
    }

    // The new kinds: shapes are checked on every write, constraints when publishing.

    [Fact]
    public async Task Values_of_the_new_kinds_are_checked_and_normalised_on_write()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));

        var written = (await Patch(host, page, new JsonObject
        {
            ["price"] = "19.900",
            ["status"] = "inReview",
            ["keywords"] = new JsonArray("one", "two"),
            ["history"] = new JsonArray("draft"),
            ["alias"] = "short-name",
            ["location"] = new JsonObject { ["lat"] = 59.9, ["lng"] = 10.75 },
            ["extra"] = new JsonObject { ["any"] = new JsonArray(1, "two") },
        })).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!;
        Assert.Equal("19.9", (string?)written["price"]);
        Assert.Equal("inReview", (string?)written["status"]);
        Assert.Equal(["one", "two"], JsonAssert.Strings(written["keywords"]));
        Assert.Equal(10.75, (double)written["location"]!["lng"]!);
        Assert.Equal("two", (string?)written["extra"]!["any"]![1]);
        // A JSON number is accepted for a decimal, and comes back as a string.
        Assert.Equal("2.5", (string?)(await Patch(host, page, new JsonObject { ["price"] = 2.5 })).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["price"]);

        foreach (var (field, value) in new (string, JsonNode?)[]
        {
            ("price", "cheap"),
            ("price", "1e3"),
            ("status", "archived"),
            ("keywords", new JsonArray("ok", 3)),
            ("keywords", new JsonArray("ok", null)),
            ("history", new JsonArray("gone")),
            ("location", new JsonObject { ["lat"] = 91, ["lng"] = 0 }),
            ("location", new JsonObject { ["lat"] = 1, ["lng"] = 2, ["alt"] = 3 }),
            ("scores", "1,2"),
        })
        {
            var problem = (await Patch(host, page, new JsonObject { [field] = value?.DeepClone() })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
            Assert.Equal("/fields/" + field, ((string?)problem["errors"]![0]!["pointer"])?[..(field.Length + 8)]);
        }
    }

    [Fact]
    public async Task Constraints_on_the_new_kinds_hold_when_publishing()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main", extra: new JsonObject
        {
            ["price"] = "1000.01",
            ["keywords"] = new JsonArray("fine", "a keyword that is far too long", "c", "d", "e", "f"),
            ["scores"] = new JsonArray(3, 11),
            ["alias"] = "Not A Slug",
        }));
        var problem = (await host.Authoring.PostJson($"entries/{page}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        var pointers = problem["errors"]!.AsArray().Select(e => (string?)e!["pointer"]).ToList();
        Assert.Contains("/fields/price", pointers);
        Assert.Contains("/fields/keywords", pointers);
        Assert.Contains("/fields/keywords/1", pointers);
        Assert.Contains("/fields/scores/1", pointers);
        Assert.Contains("/fields/alias", pointers);
    }

    // Components inside rich text.

    [Fact]
    public async Task Rich_text_embeds_components_with_keys_validation_and_references()
    {
        await using var host = await Hosts.StartAsync();
        var target = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var page = await Entries.CreateAsync(host, Entries.LandingPage("about", site: "main", parent: target, extra: new JsonObject
        {
            ["content"] = Doc(Paragraph("Before"), ComponentNode("hero", new JsonObject
            {
                ["headline"] = "Inline",
                ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = target },
            })),
        }));

        var read = (await host.Authoring.GetJson($"entries/{page}")).Expect(HttpStatusCode.OK).Json;
        var node = read["fields"]!["content"]!["content"]![1]!;
        var key = (string?)node["attrs"]!["key"];
        Assert.Matches("^[A-Za-z0-9]{4}$", key);
        Assert.Equal("hero", (string?)node["attrs"]!["componentType"]);
        Assert.Equal("/", (string?)node["attrs"]!["fields"]!["callToAction"]!["url"]);
        // The link inside the component is in the reference index, with its path by key.
        var references = (await host.Authoring.GetJson($"entries/{target}/references")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(references, r => (string?)r!["path"] == $"content[k:{key}].callToAction");

        // Sending it back changes nothing.
        var same = (await host.Authoring.PatchJson($"entries/{page}", new JsonObject
        {
            ["set"] = new JsonObject { ["content"] = read["fields"]!["content"]!.DeepClone() },
            ["baseRevision"] = read["sys"]!["revision"]!.DeepClone(),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)same["unchanged"]!, same["changes"]!.ToJsonString());

        // Not allowed: a type the field doesn't allow, a component inside another node, and in a field that allows none.
        (await Patch(host, page, new JsonObject { ["content"] = Doc(ComponentNode("promo", [])) })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        (await Patch(host, page, new JsonObject
        {
            ["content"] = Doc(new JsonObject { ["type"] = "blockquote", ["content"] = new JsonArray(ComponentNode("faq", [])) }),
        })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        (await Patch(host, page, new JsonObject { ["body"] = Doc(ComponentNode("faq", [])) })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");

        // A key used twice in the part is refused, in rich text as in lists.
        (await Patch(host, page, new JsonObject
        {
            ["content"] = Doc(ComponentNode("faq", [], "Same"), ComponentNode("faq", [], "Same")),
        })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");

        // A required field inside an embedded component is checked when publishing.
        (await Patch(host, page, new JsonObject { ["content"] = Doc(ComponentNode("hero", [])) })).Expect(HttpStatusCode.OK);
        var missing = (await host.Authoring.PostJson($"entries/{page}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
        Assert.Equal("/fields/content/content/0/attrs/fields/headline", (string?)missing["errors"]![0]!["pointer"]);
    }

    // Computed values.

    [Fact]
    public async Task Computed_values_are_returned_with_the_fields_and_ignored_on_input()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", "Hello", site: "main", extra: new JsonObject { ["body"] = Doc(Paragraph("three short words")) }));

        var read = (await host.Authoring.GetJson($"entries/{page}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(3, (int)read["fields"]!["words"]!);
        Assert.Equal("HELLO", (string?)read["fields"]!["headingUpper"]);

        // A computed value sent back is ignored, so a read can be sent back as it is.
        var patched = (await Patch(host, page, new JsonObject { ["words"] = 99, ["heading"] = "Hi" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(3, (int)patched["entry"]!["fields"]!["words"]!);
        Assert.Equal("HI", (string?)patched["entry"]!["fields"]!["headingUpper"]);

        // A draft that can't be read as the C# type yet (no heading) computes nothing.
        var empty = (await Patch(host, page, new JsonObject { ["heading"] = null })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(empty["entry"]!["fields"]!["headingUpper"]);

        (await Patch(host, page, new JsonObject { ["heading"] = "Live" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        var published = (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!;
        Assert.Equal("LIVE", (string?)published["headingUpper"]);
        Assert.Equal(3, (int)published["words"]!);
    }

    // Tree rules and allowed sites.

    [Fact]
    public async Task Tree_rules_decide_which_pages_can_be_children_at_create()
    {
        await using var host = await Hosts.StartAsync();
        var landing = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        JsonObject Page(string type, string slug, string? parent, string site = "main")
        {
            var body = new JsonObject { ["type"] = type, ["site"] = site, ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = slug } };
            if (parent is not null)
            {
                body["parent"] = parent;
            }
            return body;
        }

        var folder = await Entries.CreateAsync(host, Page("folderPage", "folder", landing));
        // A folder page takes landing pages only.
        (await host.Authoring.PostJson("entries", Entries.LandingPage("under-folder", site: "main", parent: folder))).Expect(HttpStatusCode.Created);
        var wrongChild = (await host.Authoring.PostJson("entries", Page("folderPage", "nested", folder))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
        Assert.Contains("'folderPage' takes children of type 'landingPage'", (string?)wrongChild["detail"], StringComparison.Ordinal);

        // A legal page goes under a landing page, is a leaf, and isn't a root.
        var legal = await Entries.CreateAsync(host, Page("legalPage", "terms", landing));
        (await host.Authoring.PostJson("entries", Page("legalPage", "root-terms", null))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
        (await host.Authoring.PostJson("entries", Page("legalPage", "in-folder", folder))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
        var underLeaf = (await host.Authoring.PostJson("entries", Entries.LandingPage("under-leaf", site: "main", parent: legal))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
        Assert.Contains("leaf page", (string?)underLeaf["detail"], StringComparison.Ordinal);

        // [AllowedIn<MainSite>]: not in the docs site.
        var docsRoot = await Entries.CreateAsync(host, Entries.LandingPage("docs-home", site: "docs"));
        (await host.Authoring.PostJson("entries", Page("legalPage", "docs-terms", docsRoot, "docs"))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    // Terms.

    [Fact]
    public async Task Terms_may_nest_many_levels_and_still_without_cycles()
    {
        await using var host = await Hosts.StartAsync();
        // In one transaction, which holds back the event log for the other tests on the server: enough levels, and no more.
        const int levels = 100;
        var steps = new JsonArray([.. Enumerable.Range(0, levels).Select(i => (JsonNode)new JsonObject
        {
            ["create"] = "tag", ["key"] = $"t{i}",
            ["fields"] = i == 0 ? new JsonObject { ["label"] = "Top" } : new JsonObject { ["label"] = "Level " + string.Concat($"{i}".Select(c => (char)('a' + c - '0'))), ["parent"] = new JsonObject { ["$key"] = $"t{i - 1}" } },
        })]);
        var applied = (await host.Authoring.PostConfirmed("plans/apply", new JsonObject
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1, ["namespace"] = "8a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d", ["changeset"] = new JsonObject { ["title"] = "Terms" }, ["steps"] = steps, ["publish"] = true,
            },
        })).Expect(HttpStatusCode.OK).Json;
        var terms = applied["steps"]!.AsArray().Select(s => (string)s!["entry"]!).ToList();

        // Written: the last one is under the first, however far.
        var cycle = (await Cs.PatchAsync(host, terms[0], null, new JsonObject { ["parent"] = terms[^1] })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains("cycle", (string?)cycle["detail"], StringComparison.Ordinal);

        // Published: the write was accepted while the chain was broken in the middle, and publishing it once it isn't is refused.
        var other = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Other", ["parent"] = terms[^1] } });
        await Database.ExecuteAsync(host, "UPDATE aronia.reference_index SET field_path = 'was' WHERE field_path = 'parent' AND from_entry_id = $1::uuid", terms[50]);
        (await Cs.PatchAsync(host, terms[0], null, new JsonObject { ["parent"] = other })).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(host, "UPDATE aronia.reference_index SET field_path = 'parent' WHERE field_path = 'was'");
        cycle = (await host.Authoring.PostJson($"entries/{terms[0]}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains("cycle", (string?)cycle["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_term_has_an_optional_parent_term_without_cycles()
    {
        await using var host = await Hosts.StartAsync();
        JsonObject Tag(string label, string? parent = null)
        {
            var fields = new JsonObject { ["label"] = label };
            if (parent is not null)
            {
                fields["parent"] = parent;
            }
            return new JsonObject { ["type"] = "tag", ["fields"] = fields };
        }
        var top = await Entries.CreateAndPublishAsync(host, Tag("Top"));
        var middle = await Entries.CreateAndPublishAsync(host, Tag("Middle", top));
        var bottom = await Entries.CreateAsync(host, Tag("Bottom", middle));

        var read = (await host.Authoring.GetJson($"entries/{bottom}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(middle, (string?)read["fields"]!["parent"]!["id"]);
        Assert.Equal("Middle", (string?)read["fields"]!["parent"]!["sys"]!["title"]);

        (await Patch(host, top, new JsonObject { ["parent"] = top })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        var cycle = (await Patch(host, top, new JsonObject { ["parent"] = bottom })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains("cycle", (string?)cycle["detail"], StringComparison.Ordinal);
        // The parent is a tag: another type is refused.
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        (await Patch(host, top, new JsonObject { ["parent"] = author })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
    }

    // id@version and PUT …/parts/{locale}.

    [Fact]
    public async Task A_version_is_read_with_id_at_version()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", "First", site: "main"));
        var first = (string)(await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK).Json["entry"]!["sys"]!["version"]!;
        (await Patch(host, page, new JsonObject { ["heading"] = "Second" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);

        var old = (await host.Authoring.GetJson($"entries/{page}@{first}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("First", (string?)old["fields"]!["heading"]);
        Assert.Equal(first, (string?)old["sys"]!["version"]);
        Assert.Equal("unpublished", (string?)old["sys"]!["status"]);
        Assert.Equal("Second", (string?)(await host.Authoring.GetJson($"entries/{page}")).Json["fields"]!["heading"]);

        // A version can only be read.
        (await host.Authoring.PatchJson($"entries/{page}@{first}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "x" } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badRef");
        (await host.Authoring.GetJson($"entries/{page}@{Guid.NewGuid()}")).Problem(HttpStatusCode.NotFound, "not_found", "version");
    }

    [Fact]
    public async Task Replacing_a_part_needs_the_current_revision_and_sending_back_a_read_changes_nothing()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var read = (await host.Authoring.GetJson($"entries/{root}?locale=en")).Expect(HttpStatusCode.OK).Json;
        var revision = (long)read["sys"]!["revision"]!;
        var fields = read["fields"]!.AsObject();
        JsonObject Part(params string[] keys)
        {
            var part = new JsonObject();
            foreach (var key in keys)
            {
                part[key] = fields[key]?.DeepClone();
            }
            return part;
        }

        var invariant = Part("publishedOn", "author", "tags", "related");
        var same = (await host.Authoring.SendJsonAsync(HttpMethod.Put, $"entries/{root}/parts/invariant", new JsonObject { ["fields"] = invariant, ["baseRevision"] = revision }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)same["unchanged"]!);

        // The en variant replaced whole: fields left out go back to their defaults.
        var replaced = (await host.Authoring.SendJsonAsync(HttpMethod.Put, $"entries/{root}/parts/en",
            new JsonObject { ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Replaced" } },
            r => r.Headers.TryAddWithoutValidation("If-Match", $"\"{revision}\""))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Replaced", (string?)replaced["entry"]!["fields"]!["heading"]);
        Assert.Null(replaced["entry"]!["fields"]!["summary"]);
        Assert.Equal(author, (string?)replaced["entry"]!["fields"]!["author"]!["id"]);

        // A stale revision, a field of the other part, and a type without variants are refused.
        (await host.Authoring.SendJsonAsync(HttpMethod.Put, $"entries/{root}/parts/en", new JsonObject { ["fields"] = new JsonObject(), ["baseRevision"] = revision }))
            .Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        var current = (long)replaced["entry"]!["sys"]!["revision"]!;
        (await host.Authoring.SendJsonAsync(HttpMethod.Put, $"entries/{root}/parts/en", new JsonObject { ["fields"] = new JsonObject { ["publishedOn"] = "2027-01-01" }, ["baseRevision"] = current }))
            .Problem(HttpStatusCode.BadRequest, "usage", "unknownField");
        (await host.Authoring.SendJsonAsync(HttpMethod.Put, $"entries/{author}/parts/en", new JsonObject { ["fields"] = new JsonObject(), ["baseRevision"] = 1 }))
            .Expect(HttpStatusCode.OK);
        var page = await Entries.CreateAsync(host, Entries.LandingPage("page", site: "main"));
        (await host.Authoring.SendJsonAsync(HttpMethod.Put, $"entries/{page}/parts/en", new JsonObject { ["fields"] = new JsonObject(), ["baseRevision"] = 1 }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    // M2-A review fixes.

    [Fact]
    public async Task A_nested_path_into_a_null_object_or_component_is_a_typed_bad_path()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("child", "Child", author, parent: root));

        var social = (await Patch(host, article, new JsonObject { ["social.title"] = "x" })).Problem(HttpStatusCode.BadRequest, "usage", "badPath");
        Assert.Contains("'social' is null; set the whole object", (string?)social["detail"], StringComparison.Ordinal);
        var feature = (await Patch(host, article, new JsonObject { ["feature.headline"] = "x" })).Problem(HttpStatusCode.BadRequest, "usage", "badPath");
        Assert.Contains("'feature' is null; set the whole component", (string?)feature["detail"], StringComparison.Ordinal);

        // Once set whole, nested paths work.
        (await Patch(host, article, new JsonObject { ["social"] = new JsonObject { ["title"] = "Social" } })).Expect(HttpStatusCode.OK);
        var patched = (await Patch(host, article, new JsonObject { ["social.title"] = "Better" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Better", (string?)patched["entry"]!["fields"]!["social"]!["title"]);
        (await Patch(host, article, new JsonObject { ["feature"] = new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "One" } } })).Expect(HttpStatusCode.OK);
        var headline = (await Patch(host, article, new JsonObject { ["feature.headline"] = "Two" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Two", (string?)headline["entry"]!["fields"]!["feature"]!["fields"]!["headline"]);
    }

    [Fact]
    public async Task References_stay_within_a_site_or_point_to_shared_entries()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var mainPage = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));

        // A docs article can't point to a page of the main site.
        var crossing = (await host.Authoring.PostJson("entries", Entries.Article("x", "X", author, parent: root, extra: new JsonObject { ["related"] = mainPage })))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "crossSite");
        Assert.Equal("/fields/related", (string?)crossing["errors"]![0]!["pointer"]);
        (await host.Authoring.PostJson("entries", Entries.Article("y", "Y", author, parent: root, extra: new JsonObject
        {
            ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = mainPage },
        }))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "crossSite");

        // A shared entry may point to a site's entry optionally (it resolves only there)...
        var hero = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "hero",
            ["fields"] = new JsonObject { ["headline"] = "Shared", ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = mainPage } },
        });
        Assert.NotNull(hero);
        // ...and site-scoped entries point to shared ones (the author).
        (await host.Authoring.PostJson("entries", Entries.Article("z", "Z", author, parent: root))).Expect(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_shared_standalone_component_has_variants_and_falls_back_through_the_chain()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var hero = await Entries.CreateAsync(host, new JsonObject { ["type"] = "hero", ["locale"] = "en", ["fields"] = new JsonObject { ["headline"] = "Welcome" } });
        (await host.Authoring.PostJson($"entries/{hero}/publish")).Expect(HttpStatusCode.OK);
        var heroRead = (await host.Authoring.GetJson($"entries/{hero}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["en"], JsonAssert.Strings(heroRead["sys"]!["locales"]));

        var article = await Entries.CreateAsync(host, Entries.Article("child", "Child", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(new JsonObject { ["type"] = "hero", ["ref"] = hero }),
        }));
        (await host.Authoring.PostJson($"entries/{article}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["slug"] = "barn", ["heading"] = "Barn" } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Hjem" } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);

        // The nb article shows the hero's en variant: the first live variant in nb's chain.
        var nb = (await host.Query.GetJson("sites/docs/resolve?path=/nb/barn")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!;
        Assert.Equal("Welcome", (string?)nb["sections"]![0]!["fields"]!["headline"]);

        // With an nb variant of the hero, nb readers get it.
        (await host.Authoring.PostJson($"entries/{hero}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["headline"] = "Velkommen" } })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{hero}/publish")).Expect(HttpStatusCode.OK);
        nb = (await host.Query.GetJson("sites/docs/resolve?path=/nb/barn")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!;
        Assert.Equal("Velkommen", (string?)nb["sections"]![0]!["fields"]!["headline"]);
        var en = (await host.Query.GetJson("sites/docs/resolve?path=/en/child")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!;
        Assert.Equal("Welcome", (string?)en["sections"]![0]!["fields"]!["headline"]);
    }

    [Fact]
    public async Task Component_keys_are_unique_per_part()
    {
        await using var host = await Hosts.StartAsync();
        var faq = new JsonObject { ["key"] = "Same", ["type"] = "faq", ["fields"] = new JsonObject() };
        var note = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "note",
            ["locale"] = "en",
            ["fields"] = new JsonObject { ["heading"] = "Note", ["sections"] = new JsonArray(faq.DeepClone()) },
        });
        // The en variant may use a key the invariant part uses...
        (await Patch(host, note, new JsonObject { ["blocks"] = new JsonArray(faq.DeepClone()) }, "en")).Expect(HttpStatusCode.OK);
        // ...but not twice in one part.
        (await Patch(host, note, new JsonObject { ["blocks"] = new JsonArray(faq.DeepClone(), faq.DeepClone()) }, "en"))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
    }

    [Fact]
    public async Task Writing_a_new_locale_with_an_update_emits_variant_created()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        (await Patch(host, author, new JsonObject { ["bio"] = "Hei" }, "nb")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE type = 'entry.variantCreated' AND entry_id = $1 AND payload->>'locale' = 'nb'", Guid.Parse(author)));
    }

    [Fact]
    public async Task A_publish_and_an_unpublish_of_its_required_target_never_both_succeed()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("child", "Child", author, parent: root));

        // Both wait for the publish lock, then run one after the other in some order.
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var holder = await storage.BeginAsync(Ct))
        {
            await holder.Content.AcquirePublishLockAsync(Ct);
            var publish = host.Authoring.PostJson($"entries/{article}/publish");
            var unpublish = host.Authoring.PostJson($"entries/{author}/unpublish");
            await Task.Delay(100, Ct);
            Assert.False(publish.IsCompleted || unpublish.IsCompleted);
            await holder.RollbackAsync(Ct);
            var results = await Task.WhenAll(publish, unpublish);
            Assert.Equal(1, results.Count(r => r.Status == HttpStatusCode.OK));
            Assert.Contains(results, r => r.Status == HttpStatusCode.UnprocessableEntity && (string?)r.Json["reason"] is "referenced" or "requiredRefNotLive");
        }

        // Whatever the order, published content never holds a required reference to an entry that isn't live.
        var articleLive = (await host.Query.GetJson("sites/docs/resolve?path=/en/child")).Status == HttpStatusCode.OK;
        var authorLive = (string?)(await host.Authoring.GetJson($"entries/{author}")).Json["sys"]!["status"] != "unpublished";
        Assert.True(!articleLive || authorLive);
    }

    /// <summary>
    /// An authoring read with nulls at depth (an unpublished shared component's fields, an embedded component's missing
    /// required field), kept as tests/fixtures/authoring/article-draft.json. The client's Draft&lt;E&gt; type is checked
    /// against the same JSON (packages/client/test/draft.test.ts). <c>ARONIA_UPDATE_SNAPSHOTS=1</c> rewrites it.
    /// </summary>
    [Fact]
    public async Task An_authoring_read_matches_the_shared_draft_fixture()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var hero = await Entries.CreateAsync(host, new JsonObject { ["type"] = "hero", ["locale"] = "en", ["fields"] = new JsonObject { ["headline"] = "Shared" } });
        var article = await Entries.CreateAsync(host, Entries.Article("child", "Child", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(
                new JsonObject { ["key"] = "s1", ["type"] = "hero", ["ref"] = hero },
                new JsonObject { ["key"] = "e1", ["type"] = "hero", ["fields"] = new JsonObject() }),
        }));
        var read = (await host.Authoring.GetJson($"entries/{article}")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(read["fields"]!["sections"]![0]!["fields"]);
        Assert.Null(read["fields"]!["sections"]![1]!["fields"]!["headline"]);

        // Ids differ per run: number them in order of appearance.
        var text = read.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        var ids = new Dictionary<string, string>();
        text = System.Text.RegularExpressions.Regex.Replace(text, "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}",
            m => ids.TryGetValue(m.Value, out var known) ? known : ids[m.Value] = $"00000000-0000-7000-8000-{ids.Count + 1:D12}");
        var path = Path.Combine(RepositoryRoot(), "tests", "fixtures", "authoring", "article-draft.json");
        if (Environment.GetEnvironmentVariable("ARONIA_UPDATE_SNAPSHOTS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, text + "\n", Ct);
        }
        Assert.Equal(text + "\n", (await File.ReadAllTextAsync(path, Ct)).Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    internal static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("The repository root wasn't found.");
    }
}
