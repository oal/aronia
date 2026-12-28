using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Hosting;
using Aronia.Schema;
using Aronia.TestModel;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The test model with its manifest edited: a host starts on an older model, and the same database is then started on a
/// newer one (<see cref="AroniaTestHost.RestartAsync()"/>), as a deploy does. The model is the running test's own.
/// </summary>
internal sealed class EditedModel : IContentModel
{
    private static readonly AsyncLocal<ContentModel?> Current = new();

    public static ContentModel Model => Current.Value ?? TestModel.TestModel.Model;

    /// <summary>The model hosts the running test starts from now on have.</summary>
    public static void Use(Action<JsonObject> edit, params IContentTypeInfo[] replaced)
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        edit(manifest);
        // As the generator writes them: the planner goes through the types in this order.
        var types = manifest["types"]!.AsArray().Select(t => t!.DeepClone()).OrderBy(t => (string)t["key"]!, StringComparer.Ordinal).ToArray();
        manifest["types"] = new JsonArray(types);
        var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
        manifest["hash"] = hash;
        var keys = types.Select(t => (string)t["key"]!).ToHashSet(StringComparer.Ordinal);
        Current.Value = new ContentModel(manifest.ToJsonString(), hash,
            [.. TestModel.TestModel.Model.Types.Where(t => keys.Contains(t.Key)).Select(t => replaced.FirstOrDefault(r => r.Key == t.Key) ?? t)], TestModel.TestModel.Model.Sites);
    }

    /// <summary>A host on the model, serving its sites as the edited manifest declares them (a path's locale follows its strategy and locales).</summary>
    public static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null, Action<AroniaBuilder>? configure = null, AroniaPostgres? server = null,
        bool listen = false) =>
        AroniaTestHost.StartAsync<EditedModel>(cms =>
        {
            cms.AddSite<Main>().AddSite<Docs>();
            configure?.Invoke(cms);
        }, configuration: configuration, server: server, listen: listen);

    /// <summary>A site as the model's manifest declares it.</summary>
    public static SiteDefinition Site(string id) => ContentSchema.Parse(Model.ManifestJson).FindSite(id)!;

    private sealed class Main : ISite
    {
        public static SiteDefinition Definition => Site("main");
    }

    private sealed class Docs : ISite
    {
        public static SiteDefinition Definition => Site("docs");
    }

    public static JsonObject Field(JsonObject manifest, string type, string key) =>
        (JsonObject)SchemaPlanTests.Type(manifest, type)["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    /// <summary>Renames a type wherever the model names it, with <c>[RenamedFrom]</c>.</summary>
    public static void RenameType(JsonObject manifest, string from, string to)
    {
        var type = SchemaPlanTests.Type(manifest, from);
        type["key"] = to;
        type["renamedFrom"] = new JsonArray(from);
        Replace(manifest);

        void Replace(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (name, value) in obj.ToList())
                    {
                        if (name is "components" or "targets" or "childTypes" or "parentTypes" or "types" or "tokens" && value is JsonArray names)
                        {
                            for (var i = 0; i < names.Count; i++)
                            {
                                if (names[i] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String && (string?)v is { } text)
                                {
                                    names[i] = text == from ? to : text.Replace($"mount:{from}:", $"mount:{to}:", StringComparison.Ordinal);
                                }
                            }
                        }
                        Replace(value);
                    }
                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        Replace(item);
                    }
                    break;
            }
        }
    }

    public static void RenameField(JsonObject manifest, string type, string from, string to)
    {
        var field = Field(manifest, type, from);
        field["key"] = to;
        field["renamedFrom"] = new JsonArray(from);
        var owner = SchemaPlanTests.Type(manifest, type);
        if ((string?)owner["titleField"] == from)
        {
            owner["titleField"] = to;
        }
        if ((string?)owner["singletonKey"] == from)
        {
            owner["singletonKey"] = to;
        }
        foreach (var other in manifest["types"]!.AsArray())
        {
            if (other!["route"]?["tokens"] is JsonArray tokens)
            {
                for (var i = 0; i < tokens.Count; i++)
                {
                    tokens[i] = (string?)tokens[i] == $"mount:{type}:{from}" ? $"mount:{type}:{to}" : (string)tokens[i]!;
                }
            }
        }
    }
}

/// <summary>Types, fields and enum members renamed in one plan, whatever order the plan names the types in (docs/spec/04-schema.md#applying-plans).</summary>
public sealed class SchemaRenameTests
{
    /// <summary>The older model: a hero may refer to a tag, and a note has a status.</summary>
    private static void Older(JsonObject m)
    {
        SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(JsonNode.Parse(
            """{ "key": "badge", "kind": "ref", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "targets": ["tag"] }"""));
        SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(EditedModel.Field(m, "landingPage", "status").DeepClone());
        var status = (JsonObject)m["enums"]![0]!;
        status["values"] = new JsonArray("draft", "inReview", "live");
        status.Remove("renamedFrom");
    }

    /// <summary>The older model with its enum's <c>live</c> renamed to <c>published</c>.</summary>
    private static void Newer(JsonObject m)
    {
        var status = m["enums"]![0]!.DeepClone();
        Older(m);
        m["enums"]![0] = status;
    }

    private static Task<long> HoldingAsync(AroniaTestHost host, string entry, string table, string text) =>
        Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.{table} WHERE entry_id = $1::uuid AND CAST({(table is "drafts" or "versions" ? "data" : "doc")} AS text) LIKE $2", entry, "%\"" + text + "\"%");

    private static async Task AssertPurgedAsync(AroniaTestHost host, params string[] tags)
    {
        foreach (var tag in tags)
        {
            Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'schema.applied' AND $1 = ANY(cache_tags)", tag) == 1, $"'{tag}' isn't purged");
        }
    }

    /// <summary>A published note with a hero and a question in an accordion, drafted in the shared draft and in a changeset.</summary>
    private static async Task<(string Note, string Tag, string Changeset)> NoteAsync(AroniaTestHost host)
    {
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Bikes" } });
        var note = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "note",
            ["locale"] = "en",
            ["fields"] = new JsonObject
            {
                ["heading"] = "A note",
                ["summary"] = "In short",
                ["status"] = "live",
                ["sections"] = new JsonArray(
                    new JsonObject { ["type"] = "hero", ["key"] = "h", ["fields"] = new JsonObject { ["headline"] = "Ride", ["badge"] = tag } },
                    new JsonObject
                    {
                        ["type"] = "faq",
                        ["key"] = "f",
                        ["fields"] = new JsonObject
                        {
                            ["items"] = new JsonArray(new JsonObject { ["type"] = "faqItem", ["key"] = "i", ["fields"] = new JsonObject { ["question"] = "Why?", ["answer"] = new JsonObject { ["$markdown"] = "Because." } } }),
                        },
                    }),
            },
        });
        (await Cs.PatchAsync(host, note, null, new JsonObject { ["tagline"] = "Drafted" })).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, note, changeset, new JsonObject { ["tagline"] = "In a changeset" })).Expect(HttpStatusCode.OK);
        return (note, tag, changeset);
    }

    /// <summary>The keys components and types are renamed to, before and after the types that embed them in the plan's order.</summary>
    [Theory]
    [InlineData("memo", "banner", "accordion", "askedQuestion")]
    [InlineData("jotting", "splash", "zebraList", "inquiry")]
    public async Task Nested_components_and_the_type_that_embeds_them_are_renamed_in_one_plan(string note, string hero, string faq, string faqItem)
    {
        EditedModel.Use(Older);
        await using var older = await EditedModel.StartAsync();
        var (id, tag, changeset) = await NoteAsync(older);

        EditedModel.Use(m =>
        {
            Newer(m);
            EditedModel.RenameField(m, "note", "summary", "blurb");
            EditedModel.RenameField(m, "faqItem", "question", "prompt");
            EditedModel.RenameType(m, "note", note);
            EditedModel.RenameType(m, "hero", hero);
            EditedModel.RenameType(m, "faq", faq);
            EditedModel.RenameType(m, "faqItem", faqItem);
        });
        await using var host = await older.RestartAsync();

        foreach (var table in new[] { "published_documents", "draft_documents", "drafts" })
        {
            foreach (var old in new[] { "note", "hero", "faq", "faqItem", "summary", "question", "live" })
            {
                Assert.True(await HoldingAsync(host, id, table, old) == 0, $"{table} still holds '{old}'");
            }
            foreach (var now in new[] { hero, faq, faqItem, "prompt" })
            {
                Assert.True(await HoldingAsync(host, id, table, now) > 0, $"{table} doesn't hold '{now}'");
            }
        }
        await AssertPurgedAsync(host, $"e:{id}", $"l:main:{note}:en", "l:main:note:en", $"l:docs:{note}:nb");

        // The component's reference stays in the index, and what is served and published next is the renamed shape.
        var references = (await host.Authoring.GetJson($"entries/{tag}/references")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(references, r => (string?)r!["from"]!["id"] == id && (string?)r["path"] == "sections[k:h].badge" && (bool)r["published"]!);
        Assert.Equal(id, (string?)Assert.Single((await host.Query.GetJson($"entries?site=main&type={note}&where[status]=published")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())!["id"]);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var fields = (await host.Query.GetJson($"entries/{id}?site=main")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal([hero, faq], fields["sections"]!.AsArray().Select(s => (string?)s!["type"]));
        Assert.Equal("Why?", (string?)fields["sections"]![1]!["fields"]!["items"]![0]!["fields"]!["prompt"]);
        Assert.Equal("In a changeset", (string?)fields["tagline"]);
    }

    [Fact]
    public async Task A_component_field_is_pruned_in_the_plan_that_renames_the_component_and_the_type_that_embeds_it()
    {
        EditedModel.Use(Older);
        await using var older = await EditedModel.StartAsync();
        var (id, tag, _) = await NoteAsync(older);

        EditedModel.Use(m =>
        {
            Newer(m);
            SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Remove(EditedModel.Field(m, "hero", "badge"));
            EditedModel.RenameType(m, "note", "memo");
            EditedModel.RenameType(m, "hero", "banner");
        });
        await using var host = await older.RestartAsync();
        await SchemaPlanTests.ApplyAsync(host, allowDestructive: true);

        foreach (var table in new[] { "published_documents", "draft_documents", "drafts" })
        {
            Assert.Equal(0, await HoldingAsync(host, id, table, "badge"));
            Assert.Equal(0, await HoldingAsync(host, id, table, "hero"));
        }
        Assert.Empty((await host.Authoring.GetJson($"entries/{tag}/references")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        await AssertPurgedAsync(host, $"e:{id}");
    }

    [Fact]
    public async Task Renaming_an_entry_type_alone_purges_the_responses_that_name_it()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(older);
        var before = (await older.Query.GetJson($"entries/{root}?site=docs")).Expect(HttpStatusCode.OK);
        Assert.Equal("author", (string?)before.Json["fields"]!["author"]!["type"]);

        EditedModel.Use(m => EditedModel.RenameType(m, "author", "writer"));
        await using var host = await older.RestartAsync();

        // The article's response shows the author's type in its stub, and doesn't carry the author's own tag.
        Assert.Equal("writer", (string?)(await host.Query.GetJson($"entries/{root}?site=docs")).Json["fields"]!["author"]!["type"]);
        Assert.DoesNotContain($"e:{author}", before.Header("Cache-Tag")!);
        await AssertPurgedAsync(host, "s:main", "s:docs", "r:docs:nb", "l:docs:author:en", "l:docs:writer:en");
    }

    [Fact]
    public async Task A_route_pattern_changes_in_the_plan_that_renames_the_settings_it_is_mounted_by()
    {
        EditedModel.Use(m => SchemaPlanTests.Type(m, "story")["route"]!["tokens"] = new JsonArray("mount:settings:newsPage", "slug"));
        await using var older = await EditedModel.StartAsync();
        var root = await Routes.PageAsync(older, "home");
        var news = await Routes.PageAsync(older, "news", root);
        await Routes.SettingsAsync(older, news);
        var story = await Entries.CreateAndPublishAsync(older, Routes.Story("hello"));
        Assert.Equal(story, await Routes.EntryAtAsync(older, "/news/hello"));

        // The settings come after the stories in the plan.
        EditedModel.Use(m =>
        {
            EditedModel.RenameField(m, "settings", "newsPage", "storiesPage");
            EditedModel.RenameType(m, "settings", "website");
        });
        await using var host = await older.RestartAsync();

        Assert.Equal(story, await Routes.EntryAtAsync(host, "/news/2027/hello"));
        Assert.Equal(("/news/2027/hello", 301), await Routes.RedirectAsync(host, "/news/hello"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Drafted_pages_keep_their_routes_in_the_plan_that_renames_what_they_are_mounted_by(bool renameType)
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var root = await Routes.PageAsync(older, "home");
        await Routes.SettingsAsync(older, await Routes.PageAsync(older, "news", root));
        var drafted = await Entries.CreateAsync(older, Routes.Story("drafted"));
        // In the changeset, stories are mounted under another page.
        var other = await Routes.PageAsync(older, "other", root);
        var changeset = await Cs.CreateAsync(older);
        var settings = (string)(await older.Authoring.GetJson("singletons/settings?site=main")).Expect(HttpStatusCode.OK).Json["id"]!;
        (await Cs.PatchAsync(older, settings, changeset, new JsonObject { ["newsPage"] = other })).Expect(HttpStatusCode.OK);
        var created = Routes.Story("created");
        created["changeset"] = changeset;
        var inChangeset = await Entries.CreateAsync(older, created);

        // Both types' documents are projected again, the stories first in the plan.
        EditedModel.Use(m =>
        {
            EditedModel.RenameField(m, "story", "heading", "headline");
            EditedModel.RenameField(m, "settings", "newsPage", "storiesPage");
            if (renameType)
            {
                EditedModel.RenameType(m, "settings", "website");
            }
        });
        await using var host = await older.RestartAsync();

        // The mounts are kept under their new key only, published and in the changeset, as in a database that never had the old one (#191).
        var key = renameType ? "mount:website.storiesPage" : "mount:settings.storiesPage";
        foreach (var table in new[] { "routes", "draft_routes" })
        {
            Assert.True(await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.{table} WHERE kind = 'mount' AND anchor_key = $1", key) > 0, $"{table} has no mount under '{key}'");
            Assert.Equal(0, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.{table} WHERE kind = 'mount' AND anchor_key <> $1", key));
        }

        foreach (var (token, entry, path) in new[]
        {
            (await PreviewTests.PreviewTokenAsync(host, "main", shared: true), drafted, "/news/2027/drafted"),
            (await PreviewTests.PreviewTokenAsync(host, "main", shared: false, changeset), inChangeset, "/other/2027/created"),
        })
        {
            Assert.Equal(entry, (string?)(await host.Query.GetJson($"sites/main/resolve?path={path}", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["entry"]?["id"]);
        }
    }

    /// <summary>
    /// A field or an enum member renamed inside a component (and nothing else of the types that embed it): the documents of the
    /// entries that embed it hold the new key and member, published and drafted, as in a database that never had the old ones (#191).
    /// </summary>
    [Fact]
    public async Task Documents_that_embed_a_component_hold_its_renamed_field_and_member()
    {
        static void HeroStatus(JsonObject m) => SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(EditedModel.Field(m, "landingPage", "status").DeepClone());
        EditedModel.Use(m =>
        {
            Older(m);
            HeroStatus(m);
        });
        await using var older = await EditedModel.StartAsync();
        var (author, docs) = await Entries.DocsRootAsync(older);
        var article = await Entries.CreateAndPublishAsync(older, Entries.Article("guide", "Guide", author, docs, extra: new JsonObject
        {
            ["sections"] = new JsonArray(
                new JsonObject { ["type"] = "hero", ["key"] = "h", ["fields"] = new JsonObject { ["headline"] = "Ride", ["status"] = "live" } },
                new JsonObject
                {
                    ["type"] = "faq", ["key"] = "f",
                    ["fields"] = new JsonObject
                    {
                        ["items"] = new JsonArray(new JsonObject { ["type"] = "faqItem", ["key"] = "i", ["fields"] = new JsonObject { ["question"] = "Why?", ["answer"] = new JsonObject { ["$markdown"] = "Because." } } }),
                    },
                }),
        }));
        (await Cs.PatchAsync(older, article, null, new JsonObject { ["heading"] = "Drafted" }, "en")).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(older);
        (await Cs.PatchAsync(older, article, changeset, new JsonObject { ["heading"] = "In a changeset" }, "en")).Expect(HttpStatusCode.OK);

        EditedModel.Use(m =>
        {
            Newer(m);
            HeroStatus(m);
            EditedModel.RenameField(m, "faqItem", "question", "prompt");
        });
        await using var host = await older.RestartAsync();

        foreach (var table in new[] { "published_documents", "draft_documents" })
        {
            Assert.True(await HoldingAsync(host, article, table, "question") == 0, $"{table} still holds 'question'");
            Assert.True(await HoldingAsync(host, article, table, "live") == 0, $"{table} still holds 'live'");
            Assert.True(await HoldingAsync(host, article, table, "prompt") > 0, $"{table} doesn't hold 'prompt'");
        }
        var fields = (await host.Query.GetJson($"entries/{article}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("published", (string?)fields["sections"]![0]!["fields"]!["status"]);
        Assert.Equal("Why?", (string?)fields["sections"]![1]!["fields"]!["items"]![0]!["fields"]!["prompt"]);
    }

    /// <summary>
    /// Where the plain-object tests put a <c>LinkItem</c>: a list of the page's own (<c>landingPage.links</c>), an object inside
    /// an object (<c>seo.link</c>), a component's object (<c>hero.link</c>), also in rich text, and a list inside a list
    /// (<c>links[].more</c>, of <c>LinkNote</c>). Each has a status and a label.
    /// </summary>
    private static void ObjectModel(JsonObject m, bool renamedMember)
    {
        if (renamedMember)
        {
            Newer(m);
        }
        else
        {
            Older(m);
        }
        // The page's computed values are C# over the compiled LinkItem, which requires the label a test renames.
        SchemaPlanTests.Type(m, "landingPage").Remove("computed");
        static JsonNode Holder(string key, string kind, string obj) => JsonNode.Parse($$"""
            { "key": "{{key}}", "kind": "{{kind}}", "format": null, "required": false, "nullable": {{(kind == "object" ? "true" : "false")}}, "localized": false, "default": null, "constraints": {}, "builtIn": false, "object": "{{obj}}" }
            """)!;
        var objects = m["objects"]!.AsArray();
        var status = EditedModel.Field(m, "landingPage", "status");
        var label = Object(m, "LinkItem")["fields"]!.AsArray().Single(f => (string?)f!["key"] == "label")!;
        objects.Add(new JsonObject { ["name"] = "LinkNote", ["fields"] = new JsonArray(label.DeepClone(), status.DeepClone()) });
        Object(m, "LinkItem")["fields"]!.AsArray().Add(status.DeepClone());
        Object(m, "LinkItem")["fields"]!.AsArray().Add(Holder("more", "objects", "LinkNote"));
        Object(m, "SeoMeta")["fields"]!.AsArray().Add(Holder("link", "object", "LinkItem"));
        SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(Holder("link", "object", "LinkItem"));
    }

    private static JsonObject Object(JsonObject m, string name) => (JsonObject)m["objects"]!.AsArray().Single(o => (string?)o!["name"] == name)!;

    private static JsonObject ObjectField(JsonObject m, string name, string key) => (JsonObject)Object(m, name)["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    private static void RenameObjectField(JsonObject m, string name, string from, string to)
    {
        var field = ObjectField(m, name, from);
        field["key"] = to;
        field["renamedFrom"] = new JsonArray(from);
    }

    /// <summary>Renames a plain object's class wherever the model names it. Nothing in the manifest says so: it has no key.</summary>
    private static void RenameObject(JsonNode? node, string from, string to)
    {
        foreach (var child in node switch { JsonObject o => o.Select(p => p.Value).ToList(), JsonArray a => [.. a], _ => [] })
        {
            RenameObject(child, from, to);
        }
        if (node is JsonObject obj)
        {
            foreach (var name in new[] { "object", "name" }.Where(k => obj[k] is JsonValue v && v.GetValueKind() == JsonValueKind.String && (string?)v == from))
            {
                obj[name] = to;
            }
        }
    }

    private static JsonObject LinkValue(string label) => new()
    {
        ["label"] = label,
        ["status"] = "live",
        ["more"] = new JsonArray(new JsonObject { ["fields"] = new JsonObject { ["label"] = label + " more", ["status"] = "live" } }),
    };

    /// <summary>A page and an article that hold links wherever <see cref="ObjectModel"/> puts them, published, drafted, and drafted in a changeset.</summary>
    private static async Task<(string Page, string Article, string Changeset)> LinksAsync(AroniaTestHost host)
    {
        var (author, docs) = await Entries.DocsRootAsync(host);
        static JsonObject Hero(string label) => new() { ["headline"] = "Ride", ["link"] = LinkValue(label) };
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("links", "Links", "main", null, new JsonObject
        {
            ["links"] = new JsonArray(new JsonObject { ["key"] = "l", ["fields"] = LinkValue("In a list") }),
            ["content"] = new JsonObject
            {
                ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                ["content"] = new JsonArray(new JsonObject { ["type"] = "component", ["attrs"] = new JsonObject { ["componentType"] = "hero", ["key"] = "r", ["fields"] = Hero("In rich text") } }),
            },
        }));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", author, docs, extra: new JsonObject
        {
            ["seo"] = new JsonObject { ["title"] = "Guide", ["link"] = LinkValue("In an object") },
            ["sections"] = new JsonArray(new JsonObject { ["type"] = "hero", ["key"] = "h", ["fields"] = Hero("In a component") }),
        }));
        var changeset = await Cs.CreateAsync(host);
        foreach (var layer in new[] { null, changeset })
        {
            (await Cs.PatchAsync(host, page, layer, new JsonObject { ["heading"] = "Drafted" })).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(host, article, layer, new JsonObject { ["heading"] = "Drafted" }, "en")).Expect(HttpStatusCode.OK);
        }
        return (page, article, changeset);
    }

    private static async Task AssertDocumentsAsync(AroniaTestHost host, string[] entries, string[] gone, string[] held)
    {
        foreach (var entry in entries)
        {
            foreach (var table in new[] { "published_documents", "draft_documents" })
            {
                foreach (var old in gone)
                {
                    Assert.True(await HoldingAsync(host, entry, table, old) == 0, $"{table} still holds '{old}'");
                }
                foreach (var now in held)
                {
                    Assert.True(await HoldingAsync(host, entry, table, now) > 0, $"{table} doesn't hold '{now}'");
                }
            }
        }
    }

    private static async Task<IReadOnlyList<JsonObject>> ServedLinksAsync(AroniaTestHost host, string page, string article)
    {
        var ofPage = (await host.Query.GetJson($"entries/{page}?site=main")).Expect(HttpStatusCode.OK).Json["fields"]!;
        var ofArticle = (await host.Query.GetJson($"entries/{article}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        JsonObject[] links =
        [
            ofPage["links"]![0]!["fields"]!.AsObject(), ofPage["content"]!["content"]![0]!["attrs"]!["fields"]!["link"]!.AsObject(),
            ofArticle["seo"]!["link"]!.AsObject(), ofArticle["sections"]![0]!["fields"]!["link"]!.AsObject(),
        ];
        return [.. links, .. links.Select(l => l["more"]![0]!["fields"]!.AsObject())];
    }

    /// <summary>
    /// A plain object's renamed fields, wherever the object is stored: documents hold the new keys, as in a database that never had
    /// the old ones, and the old key is served as an alias until <c>[RenamedFrom]</c> goes (#210).
    /// </summary>
    [Fact]
    public async Task Documents_hold_the_renamed_fields_of_plain_objects()
    {
        EditedModel.Use(m => ObjectModel(m, renamedMember: false));
        await using var older = await EditedModel.StartAsync();
        var (page, article, changeset) = await LinksAsync(older);

        void Renamed(JsonObject m)
        {
            ObjectModel(m, renamedMember: false);
            RenameObjectField(m, "LinkItem", "label", "caption");
            RenameObjectField(m, "LinkNote", "label", "words");
        }
        EditedModel.Use(Renamed);
        await using var host = await older.RestartAsync();

        await AssertDocumentsAsync(host, [page, article], ["label"], ["caption", "words"]);
        await AssertPurgedAsync(host, $"e:{page}", $"e:{article}");
        var served = await ServedLinksAsync(host, page, article);
        Assert.Equal(["In a list", "In rich text", "In an object", "In a component"], served.Take(4).Select(l => (string?)l["caption"]));
        Assert.All(served.Take(4), l => Assert.Equal((string?)l["caption"], (string?)l["label"]));
        Assert.All(served.Skip(4), l => Assert.Equal((string?)l["words"], (string?)l["label"]));

        // Without [RenamedFrom] the alias goes, and drafts hold the current keys too.
        EditedModel.Use(m =>
        {
            Renamed(m);
            ObjectField(m, "LinkItem", "caption").Remove("renamedFrom");
            ObjectField(m, "LinkNote", "words").Remove("renamedFrom");
        });
        await using var contracted = await host.RestartAsync();

        await AssertDocumentsAsync(contracted, [page, article], ["label"], ["caption", "words"]);
        Assert.Equal(0, await HoldingAsync(contracted, page, "drafts", "label") + await HoldingAsync(contracted, article, "drafts", "label"));
        served = await ServedLinksAsync(contracted, page, article);
        Assert.All(served, l => Assert.False(l.ContainsKey("label")));
        Assert.Equal(["In a list", "In rich text", "In an object", "In a component"], served.Take(4).Select(l => (string?)l["caption"]));

        // The changeset drafted under the old keys publishes under the current ones.
        (await contracted.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        served = await ServedLinksAsync(contracted, page, article);
        Assert.Equal(["In a list more", "In rich text more", "In an object more", "In a component more"], served.Skip(4).Select(l => (string?)l["words"]));
    }

    /// <summary>A plain object's field renamed over two earlier ones: the values of the second go, only once that is confirmed, in the plan that renames the first.</summary>
    [Fact]
    public async Task A_plain_objects_field_named_after_two_earlier_ones_keeps_the_first_and_prunes_the_other()
    {
        EditedModel.Use(m => ObjectModel(m, renamedMember: false));
        await using var older = await EditedModel.StartAsync();
        var (page, article, changeset) = await LinksAsync(older);
        Assert.True(await HoldingAsync(older, page, "drafts", "note") > 0);

        EditedModel.Use(m =>
        {
            ObjectModel(m, renamedMember: false);
            RenameObjectField(m, "LinkItem", "label", "caption");
            ObjectField(m, "LinkItem", "caption")["renamedFrom"] = new JsonArray("label", "note");
            Object(m, "LinkItem")["fields"]!.AsArray().Remove(ObjectField(m, "LinkItem", "note"));
        });
        await using var host = await older.RestartAsync();
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem((HttpStatusCode)428, "needs_confirmation", "destructiveSteps");
        await AssertDocumentsAsync(host, [page, article], [], ["note"]);
        await SchemaPlanTests.ApplyAsync(host, allowDestructive: true);

        await AssertDocumentsAsync(host, [page, article], ["note"], ["caption"]);
        Assert.Equal(0, await HoldingAsync(host, page, "drafts", "note") + await HoldingAsync(host, article, "drafts", "note"));
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(["In a list", "In rich text", "In an object", "In a component"], (await ServedLinksAsync(host, page, article)).Take(4).Select(l => (string?)l["caption"]));
    }

    /// <summary>
    /// A field removed after the one that holds it, or it itself, was renamed: published versions still have the values under the earlier
    /// keys, so the removal waits for a confirmation, also when the attribute that named those keys is gone.
    /// </summary>
    [Theory]
    [InlineData("holder")]
    [InlineData("nested")]
    [InlineData("own")]
    public async Task A_removed_field_with_values_under_earlier_keys_only_is_destructive(string renamed)
    {
        void Before(JsonObject m)
        {
            ObjectModel(m, renamedMember: false);
            OwnFields(m);
        }
        EditedModel.Use(Before);
        await using var older = await EditedModel.StartAsync();
        var page = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("plain", "Plain", "main", null, new JsonObject
        {
            ["links"] = new JsonArray(new JsonObject { ["key"] = "l", ["fields"] = LinkValue("Only published") }),
        }));

        void Renamed(JsonObject m)
        {
            Before(m);
            if (renamed == "nested")
            {
                RenameObjectField(m, "LinkItem", "label", "caption");
            }
            else
            {
                EditedModel.RenameField(m, "landingPage", "links", "menu");
            }
        }
        EditedModel.Use(Renamed);
        await using var between = await older.RestartAsync();

        EditedModel.Use(m =>
        {
            Renamed(m);
            if (renamed == "own")
            {
                SchemaPlanTests.Type(m, "landingPage")["fields"]!.AsArray().Remove(EditedModel.Field(m, "landingPage", "menu"));
                return;
            }
            if (renamed == "holder")
            {
                EditedModel.Field(m, "landingPage", "menu").Remove("renamedFrom");
            }
            Object(m, "LinkItem")["fields"]!.AsArray().Remove(ObjectField(m, "LinkItem", renamed == "nested" ? "caption" : "status"));
        });
        await using var host = await between.RestartAsync();

        var step = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "prune")!;
        Assert.True((bool)step["destructive"]!, step.ToJsonString());
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem((HttpStatusCode)428, "needs_confirmation", "destructiveSteps");
        await SchemaPlanTests.ApplyAsync(host, allowDestructive: true);
        (await host.Query.GetJson($"entries/{page}?site=main")).Expect(HttpStatusCode.OK);
    }

    /// <summary>
    /// A field that takes another plain object class, where one of its own class's earlier keys is a field of the other: refused, and
    /// what the refusal says to do instead works.
    /// </summary>
    [Fact]
    public async Task A_field_does_not_take_a_class_that_reads_its_stored_values_as_other_fields()
    {
        static JsonObject Text(string key) => JsonNode.Parse($$"""
            { "key": "{{key}}", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }
            """)!.AsObject();
        static Action<JsonObject> Model(Action<JsonObject> edit) => m =>
        {
            ObjectModel(m, renamedMember: false);
            OwnFields(m);
            m["objects"]!.AsArray().Add(new JsonObject { ["name"] = "Button", ["fields"] = new JsonArray(Text("label")) });
            Object(m, "LinkItem")["fields"] = new JsonArray(Text("label"), Text("text"));
            // Only fields of the hero hold a class that changes.
            m["objects"]!.AsArray().Remove(Object(m, "LinkNote"));
            EditedModel.Field(m, "hero", "link")["object"] = "Button";
            edit(m);
        };
        static void Renamed(JsonObject m) => RenameObjectField(m, "Button", "label", "text");
        static void Contracted(JsonObject m)
        {
            Renamed(m);
            ObjectField(m, "Button", "text").Remove("renamedFrom");
        }
        static void Merged(JsonObject m)
        {
            m["objects"]!.AsArray().Remove(Object(m, "Button"));
            EditedModel.Field(m, "hero", "link")["object"] = "LinkItem";
        }
        static JsonObject Page() => Entries.LandingPage("stored", "stored", "main", null, new JsonObject
        {
            ["content"] = new JsonObject
            {
                ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "component",
                    ["attrs"] = new JsonObject { ["componentType"] = "hero", ["key"] = "r", ["fields"] = new JsonObject { ["headline"] = "Ride", ["link"] = new JsonObject { ["label"] = "In rich text" } } },
                }),
            },
        });
        static async Task<string> LinkAsync(AroniaTestHost host, string page) => (await host.Query.GetJson($"entries/{page}?site=main")).Expect(HttpStatusCode.OK)
            .Json["fields"]!["content"]!["content"]![0]!["attrs"]!["fields"]!["link"]!.ToJsonString();

        EditedModel.Use(Model(_ => { }));
        await using var first = await EditedModel.StartAsync();
        var page = await Entries.CreateAndPublishAsync(first, Page());
        EditedModel.Use(Model(Renamed));
        await using var second = await first.RestartAsync();
        EditedModel.Use(Model(Contracted));
        await using var third = await second.RestartAsync();
        Assert.Equal("""{"text":"In rich text"}""", await LinkAsync(third, page));

        EditedModel.Use(Model(Merged));
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => third.RestartAsync());
        Assert.Contains("one, 'LinkItem': the stored key 'label' isn't the same in each of them", refused.ToString(), StringComparison.Ordinal);

        // The class stays where it is, and a new field has the other.
        EditedModel.Use(Model(m =>
        {
            Contracted(m);
            var link = EditedModel.Field(m, "hero", "link").DeepClone();
            link["key"] = "cta";
            link["object"] = "LinkItem";
            SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(link);
        }));
        await using var expanded = await third.RestartAsync();
        Assert.Equal("""{"text":"In rich text"}""", await LinkAsync(expanded, page));
        (await Cs.PatchAsync(expanded, page, null, new JsonObject { ["heading"] = "Again" })).Expect(HttpStatusCode.OK);
        (await expanded.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("""{"text":"In rich text"}""", await LinkAsync(expanded, page));
    }

    /// <summary>
    /// A plain object's class renamed in the deploy that renames a field of it and removes another, in one held by several types and in
    /// one inside it (#274): the documents hold the new key, the removed field's values go only once that is confirmed, and what is
    /// stored under the earlier keys is still read when the class is renamed again.
    /// </summary>
    [Fact]
    public async Task Documents_hold_the_renamed_fields_of_plain_objects_whose_classes_are_renamed_too()
    {
        EditedModel.Use(m => ObjectModel(m, renamedMember: false));
        await using var older = await EditedModel.StartAsync();
        var (page, article, changeset) = await LinksAsync(older);
        var plain = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("plain", "Plain", "main", page, new JsonObject
        {
            ["links"] = new JsonArray(new JsonObject { ["key"] = "l", ["fields"] = LinkValue("Only published") }),
        }));

        void Renamed(JsonObject m)
        {
            ObjectModel(m, renamedMember: false);
            RenameObjectField(m, "LinkItem", "label", "caption");
            RenameObjectField(m, "LinkNote", "label", "words");
            Object(m, "LinkItem")["fields"]!.AsArray().Remove(ObjectField(m, "LinkItem", "note"));
            RenameObject(m, "LinkItem", "NavLink");
            RenameObject(m, "LinkNote", "NavNote");
        }
        EditedModel.Use(Renamed);
        await using var host = await older.RestartAsync();
        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!["steps"]!.AsArray();
        Assert.Equal(["NavLink rename", "NavLink prune", "NavNote rename"], plan.Where(s => s!["object"] is not null).Select(s => $"{s!["object"]} {s["kind"]}"));
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem((HttpStatusCode)428, "needs_confirmation", "destructiveSteps");
        await SchemaPlanTests.ApplyAsync(host, allowDestructive: true);

        await AssertDocumentsAsync(host, [page, article], ["label", "note"], ["caption", "words"]);
        await AssertPurgedAsync(host, $"e:{page}", $"e:{article}");
        var served = await ServedLinksAsync(host, page, article);
        Assert.Equal(["In a list", "In rich text", "In an object", "In a component"], served.Take(4).Select(l => (string?)l["caption"]));
        Assert.All(served.Take(4), l => Assert.Equal((string?)l["caption"], (string?)l["label"]));

        // The aliases go, and the class is renamed again: versions still hold the first keys, which the history alone knows now.
        EditedModel.Use(m =>
        {
            Renamed(m);
            ObjectField(m, "NavLink", "caption").Remove("renamedFrom");
            ObjectField(m, "NavNote", "words").Remove("renamedFrom");
            RenameObject(m, "NavLink", "SiteLink");
            RenameObject(m, "NavNote", "SiteNote");
        });
        await using var contracted = await host.RestartAsync();

        await AssertDocumentsAsync(contracted, [page, article], ["label", "note"], ["caption", "words"]);
        Assert.Equal(0, await HoldingAsync(contracted, page, "drafts", "label") + await HoldingAsync(contracted, article, "drafts", "label"));
        (await contracted.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        served = await ServedLinksAsync(contracted, page, article);
        Assert.Equal(["In a list", "In rich text", "In an object", "In a component"], served.Take(4).Select(l => (string?)l["caption"]));
        Assert.Equal(["In a list more", "In rich text more", "In an object more", "In a component more"], served.Skip(4).Select(l => (string?)l["words"]));

        (await Cs.PatchAsync(contracted, plain, null, new JsonObject { ["heading"] = "Again" })).Expect(HttpStatusCode.OK);
        (await contracted.Authoring.PostJson($"entries/{plain}/publish")).Expect(HttpStatusCode.OK);
        var link = (await contracted.Query.GetJson($"entries/{plain}?site=main")).Expect(HttpStatusCode.OK).Json["fields"]!["links"]![0]!["fields"]!.AsObject();
        Assert.Equal("Only published", (string?)link["caption"]);
        Assert.Equal("Only published more", (string?)link["more"]![0]!["fields"]!["words"]);
        Assert.False(link.ContainsKey("label") || link.ContainsKey("note"));
    }

    private static JsonObject Panel(string site, string field, string key, string? heading = null, string? changeset = null)
    {
        var body = new JsonObject
        {
            ["type"] = "panel",
            ["site"] = site,
            ["fields"] = new JsonObject { [field] = key, ["heading"] = heading ?? "Heading " + key },
        };
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        return body;
    }

    private static Task<Reply> SingletonAsync(AroniaTestHost host, string site, string key, string? changeset = null) =>
        host.Authoring.GetJson($"singletons/panel?site={site}&key={key}" + (changeset is null ? "" : $"&changeset={changeset}"));

    [Fact]
    public async Task Renaming_a_keyed_singletons_key_field_keeps_its_keys()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var main = await Entries.CreateAndPublishAsync(older, Panel("main", "key", "one"));
        var docs = await Entries.CreateAndPublishAsync(older, Panel("docs", "key", "two"));
        var sharedDraft = await Entries.CreateAndPublishAsync(older, Panel("main", "key", "three"));
        (await Cs.PatchAsync(older, sharedDraft, null, new JsonObject { ["heading"] = "Edited" })).Expect(HttpStatusCode.OK);
        var draftOnly = await Entries.CreateAsync(older, Panel("main", "key", "four"));
        var unpublished = await Entries.CreateAndPublishAsync(older, Panel("docs", "key", "five"));
        (await older.Authoring.PostJson($"entries/{unpublished}/unpublish")).Expect(HttpStatusCode.OK);
        var deleted = await Entries.CreateAndPublishAsync(older, Panel("main", "key", "six"));
        (await older.Authoring.PostJson($"entries/{deleted}/delete")).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(older);
        var inChangeset = await Entries.CreateAsync(older, Panel("docs", "key", "seven", changeset: changeset));

        EditedModel.Use(m => EditedModel.RenameField(m, "panel", "key", "code"));
        await using var host = await older.RestartAsync();

        foreach (var (site, key, id, heading) in new[]
        {
            ("main", "one", main, "Heading one"),
            ("docs", "two", docs, "Heading two"),
            ("main", "three", sharedDraft, "Edited"),
            ("main", "four", draftOnly, "Heading four"),
            ("docs", "five", unpublished, "Heading five"),
        })
        {
            var found = (await SingletonAsync(host, site, key)).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(id, (string?)found["id"]);
            Assert.Equal(key, (string?)found["fields"]!["code"]);
            Assert.Equal(heading, (string?)found["fields"]!["heading"]);
        }
        // The Query API finds the published ones by their keys too.
        var queried = (await host.Query.GetJson("sites/main/singletons/panel?key=one")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(main, (string?)queried["id"]);
        Assert.Equal("one", (string?)queried["fields"]!["code"]);
        Assert.Equal(docs, (string?)(await host.Query.GetJson("sites/docs/singletons/panel?key=two")).Expect(HttpStatusCode.OK).Json["id"]);

        // The deleted entry stays deleted and gives up its key; the changeset's create moves with its changeset.
        (await SingletonAsync(host, "main", "six")).Problem(HttpStatusCode.NotFound, "not_found", "singleton");
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1::uuid AND lifecycle = 'deleted' AND singleton_key IS NULL", deleted));
        Assert.Equal("seven", (string?)(await Cs.EntryAsync(host, inChangeset, changeset))["fields"]!["code"]);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(inChangeset, (string?)(await SingletonAsync(host, "docs", "seven")).Expect(HttpStatusCode.OK).Json["id"]);

        // Stored versions keep their old key, and no stored value was lost or changed.
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND data ->> 'key' = 'one' AND data ->> 'heading' = 'Heading one'", main));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1::uuid AND CAST(data AS text) LIKE '%four%' AND CAST(data AS text) LIKE '%Heading four%'", draftOnly));

        // A second create with a key already taken is refused; a new key works.
        (await host.Authoring.PostJson("entries", Panel("main", "code", "one"))).Problem(HttpStatusCode.Conflict, "conflict", "singletonExists");
        var added = await Entries.CreateAndPublishAsync(host, Panel("main", "code", "eight"));
        Assert.Equal(added, (string?)(await SingletonAsync(host, "main", "eight")).Expect(HttpStatusCode.OK).Json["id"]);
    }

    [Fact]
    public async Task Renaming_a_keyed_singletons_key_field_twice_keeps_its_keys()
    {
        static void R1(JsonObject m) => EditedModel.RenameField(m, "panel", "key", "r1");
        static void R2(JsonObject m)
        {
            R1(m);
            EditedModel.RenameField(m, "panel", "r1", "r2");
        }
        static void R3(JsonObject m)
        {
            R2(m);
            EditedModel.RenameField(m, "panel", "r2", "r3");
        }

        EditedModel.Use(R1);
        await using var first = await EditedModel.StartAsync();
        var main = await Entries.CreateAndPublishAsync(first, Panel("main", "r1", "one"));
        var docs = await Entries.CreateAndPublishAsync(first, Panel("docs", "r1", "two"));
        var draftOnly = await Entries.CreateAsync(first, Panel("main", "r1", "three"));

        // The first rename leaves published versions and the draft under r1, while new drafts are written under r2.
        EditedModel.Use(R2);
        await using var second = await first.RestartAsync();
        (await Cs.PatchAsync(second, main, null, new JsonObject { ["heading"] = "Edited" })).Expect(HttpStatusCode.OK);
        var underR2 = await Entries.CreateAndPublishAsync(second, Panel("main", "r2", "four"));

        // The second rename finds versions under r1, shared drafts under r1 and r2, and new versions under r2.
        EditedModel.Use(R3);
        await using var third = await second.RestartAsync();

        foreach (var (site, key, id, heading) in new[]
        {
            ("main", "one", main, "Edited"),
            ("docs", "two", docs, "Heading two"),
            ("main", "three", draftOnly, "Heading three"),
            ("main", "four", underR2, "Heading four"),
        })
        {
            var found = (await SingletonAsync(third, site, key)).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(id, (string?)found["id"]);
            Assert.Equal(key, (string?)found["fields"]!["r3"]);
            Assert.Equal(heading, (string?)found["fields"]!["heading"]);
        }
        Assert.Equal(1, await Database.ScalarAsync(third, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND data ->> 'r1' = 'one'", main));
        Assert.Equal(1, await Database.ScalarAsync(third, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND data ->> 'r2' = 'four'", underR2));
        Assert.Equal(1, await Database.ScalarAsync(third, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1::uuid AND CAST(data AS text) LIKE '%three%' AND CAST(data AS text) LIKE '%Heading three%'", draftOnly));
    }

    [Fact]
    public async Task A_keyed_singletons_rename_ignores_values_under_a_key_that_was_another_fields()
    {
        static void WithLabel(JsonObject m) => SchemaPlanTests.Type(m, "panel")["fields"]!.AsArray().Add(TextField("label"));
        static void Renamed(JsonObject m)
        {
            WithLabel(m);
            EditedModel.RenameField(m, "panel", "label", "note");
            EditedModel.RenameField(m, "panel", "key", "code");
        }
        static void Again(JsonObject m)
        {
            Renamed(m);
            EditedModel.RenameField(m, "panel", "code", "label");
        }

        EditedModel.Use(WithLabel);
        await using var first = await EditedModel.StartAsync();
        static JsonObject WithLabelValue(string site, string key) => new()
        {
            ["type"] = "panel",
            ["site"] = site,
            ["fields"] = new JsonObject { ["key"] = key, ["heading"] = "Heading " + key, ["label"] = "the same old label" },
        };
        var mainOne = await Entries.CreateAndPublishAsync(first, WithLabelValue("main", "one"));
        var mainTwo = await Entries.CreateAndPublishAsync(first, WithLabelValue("main", "two"));
        var docsThree = await Entries.CreateAndPublishAsync(first, WithLabelValue("docs", "three"));
        var drafted = await Entries.CreateAsync(first, WithLabelValue("docs", "drafted"));
        var changed = await Entries.CreateAndPublishAsync(first, WithLabelValue("docs", "changed"));
        (await Cs.PatchAsync(first, changed, null, new JsonObject { ["heading"] = "Heading changed again" })).Expect(HttpStatusCode.OK);

        EditedModel.Use(Renamed);
        await using var second = await first.RestartAsync();
        Assert.Equal("one", (string?)(await Cs.EntryAsync(second, mainOne))["fields"]!["code"]);
        Assert.Equal("the same old label", (string?)(await Cs.EntryAsync(second, mainOne))["fields"]!["note"]);

        // 'label' was another field's key before, and holds the same value in both entries of the site: it must not count as the key.
        EditedModel.Use(Again);
        await using var third = await second.RestartAsync();
        foreach (var (site, key, id) in new[] { ("main", "one", mainOne), ("main", "two", mainTwo), ("docs", "three", docsThree), ("docs", "drafted", drafted), ("docs", "changed", changed) })
        {
            var found = (await SingletonAsync(third, site, key)).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(id, (string?)found["id"]);
            Assert.Equal(key, (string?)found["fields"]!["label"]);
            Assert.Equal("the same old label", (string?)found["fields"]!["note"]);
        }
        (await SingletonAsync(third, "main", "the same old label")).Problem(HttpStatusCode.NotFound, "not_found", "singleton");
        (await third.Authoring.PostJson("entries", Panel("main", "label", "one"))).Problem(HttpStatusCode.Conflict, "conflict", "singletonExists");
        var added = await Entries.CreateAndPublishAsync(third, Panel("main", "label", "four"));
        Assert.Equal(added, (string?)(await SingletonAsync(third, "main", "four")).Expect(HttpStatusCode.OK).Json["id"]);
    }

    [Fact]
    public async Task A_keyed_singletons_change_of_key_refuses_two_entries_that_would_share_a_key_before_writing()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var first = await Entries.CreateAndPublishAsync(older, Panel("main", "key", "one", "Shared heading"));
        var second = await Entries.CreateAndPublishAsync(older, Panel("main", "key", "two", "Shared heading"));
        var revisions = await Database.ScalarAsync(older, "SELECT count(*) FROM aronia.schema_revisions");

        EditedModel.Use(m =>
        {
            EditedModel.RenameField(m, "panel", "key", "code");
            SchemaPlanTests.Type(m, "panel")["singletonKey"] = "heading";
        });
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => older.RestartAsync());
        Assert.Contains("entries share a site and 'heading'", refused.ToString(), StringComparison.Ordinal);
        Assert.Equal(revisions, await Database.ScalarAsync(older, "SELECT count(*) FROM aronia.schema_revisions"));
        Assert.Equal(1, await Database.ScalarAsync(older, "SELECT count(*) FROM aronia.entries WHERE id = $1::uuid AND singleton_key = 'one'", first));
        Assert.Equal(1, await Database.ScalarAsync(older, "SELECT count(*) FROM aronia.entries WHERE id = $1::uuid AND singleton_key = 'two'", second));
        Assert.Equal(1, await Database.ScalarAsync(older, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND data ? 'key' AND NOT data ? 'code'", first));

        EditedModel.Use(_ => { });
        await using var recovered = await older.RestartAsync();
        Assert.Equal(first, (string?)(await SingletonAsync(recovered, "main", "one")).Expect(HttpStatusCode.OK).Json["id"]);
        Assert.Equal(second, (string?)(await SingletonAsync(recovered, "main", "two")).Expect(HttpStatusCode.OK).Json["id"]);
    }

    [Fact]
    public async Task A_keyed_singletons_rename_refuses_an_entry_without_a_site_before_writing()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var entry = await Entries.CreateAndPublishAsync(older, Panel("main", "key", "one"));
        await Database.ExecuteAsync(older, "UPDATE aronia.entries SET site_id = NULL WHERE id = $1::uuid", entry);

        EditedModel.Use(m => EditedModel.RenameField(m, "panel", "key", "code"));
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => older.RestartAsync());
        Assert.Contains("or have no site or no 'code'", refused.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, await Database.ScalarAsync(older, "SELECT count(*) FROM aronia.entries WHERE id = $1::uuid AND singleton_key = 'one'", entry));
    }

    /// <summary>Leaves the enums to the plain objects, so nothing else plans a step for a member or has the documents projected again.</summary>
    private static void OwnFields(JsonObject m)
    {
        foreach (var type in m["types"]!.AsArray())
        {
            var fields = type!["fields"]!.AsArray();
            foreach (var field in fields.Where(f => (string?)f!["enum"] is not null || (string?)f["item"]?["enum"] is not null).ToList())
            {
                fields.Remove(field);
            }
        }
    }

    /// <summary>
    /// An enum member removed that only plain objects use (#272): the plan names the object's field and the published entries that still
    /// hold the member wherever the object is, applies without a confirmation, and an older host doesn't start beside it.
    /// </summary>
    [Fact]
    public async Task A_member_removed_from_an_enum_in_plain_objects_lists_the_entries_that_hold_it()
    {
        static void Before(JsonObject m)
        {
            ObjectModel(m, renamedMember: false);
            OwnFields(m);
        }
        EditedModel.Use(Before);
        await using var older = await EditedModel.StartAsync();
        var (page, article, _) = await LinksAsync(older);
        await Entries.CreateAndPublishAsync(older, Entries.LandingPage("plain", "Plain", "main", page, new JsonObject
        {
            ["links"] = new JsonArray(new JsonObject { ["key"] = "l", ["fields"] = new JsonObject { ["label"] = "No status" } }),
        }));

        EditedModel.Use(m =>
        {
            Before(m);
            var values = m["enums"]![0]!["values"]!.AsArray();
            values.Remove(values.Single(v => (string?)v == "live"));
            // The classes and a field that holds one are renamed as well: the values are found all the same.
            RenameObject(m, "LinkItem", "NavLink");
            var links = EditedModel.Field(m, "landingPage", "links");
            links["key"] = "menu";
            links["renamedFrom"] = new JsonArray("links");
        });
        await using var host = await older.RestartAsync();

        var steps = JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT plan::text FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1"))!)!["steps"]!.AsArray()
            .Where(s => s!["object"] is not null).ToList();
        Assert.Equal(["alterField LinkNote.status", "alterField NavLink.status"], steps.Select(s => $"{s!["kind"]} {s["object"]}.{s["field"]}").Order(StringComparer.Ordinal));
        Assert.All(steps, s =>
        {
            Assert.Contains("remove the member(s) live", (string?)s!["description"], StringComparison.Ordinal);
            Assert.Equal(new[] { page, article }.Order(StringComparer.Ordinal), s["affected"]!.AsArray().Select(a => (string)a!).Order(StringComparer.Ordinal));
            Assert.Equal(2, (int)s["affectedCount"]!);
            Assert.False((bool)s["expandCompatible"]! || (bool)s["consumerSafe"]! || (bool)s["destructive"]!);
        });

        EditedModel.Use(Before);
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => host.RestartAsync());
        Assert.Contains("status': remove", refused.ToString(), StringComparison.Ordinal);
    }

    /// <summary>An enum member renamed, used inside plain objects: documents hold the new member (#210).</summary>
    [Fact]
    public async Task Documents_hold_the_renamed_members_in_plain_objects()
    {
        EditedModel.Use(m =>
        {
            ObjectModel(m, renamedMember: false);
            OwnFields(m);
        });
        await using var older = await EditedModel.StartAsync();
        var (page, article, _) = await LinksAsync(older);

        EditedModel.Use(m =>
        {
            ObjectModel(m, renamedMember: true);
            OwnFields(m);
        });
        await using var host = await older.RestartAsync();

        await AssertDocumentsAsync(host, [page, article], ["live"], ["published"]);
        await AssertPurgedAsync(host, $"e:{page}", $"e:{article}");
        Assert.All(await ServedLinksAsync(host, page, article), l => Assert.Equal("published", (string?)l["status"]));
    }

    private static JsonObject TextField(string key) => JsonNode.Parse($$"""
        { "key": "{{key}}", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }
        """)!.AsObject();

    private static void Rename(JsonObject field, string to)
    {
        field["renamedFrom"] = new JsonArray((string?)field["key"]);
        field["key"] = to;
    }

    private static async Task<List<JsonNode>> PlannedAsync(AroniaTestHost host) =>
        [.. (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!["steps"]!.AsArray().Select(s => s!)];

    /// <summary>The last applied plan's steps.</summary>
    private static async Task<List<JsonNode>> AppliedAsync(AroniaTestHost host) =>
        [.. JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT plan::text FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1"))!)!["steps"]!.AsArray().Select(s => s!)];

    private static void AssertAffected(IEnumerable<JsonNode> steps, string kind, string owner, string field, params string[] entries)
    {
        var step = Assert.Single(steps, s => (string?)s["kind"] == kind && (string?)(s["type"] ?? s["object"]) == owner && (string?)s["field"] == field && s["affectedCount"] is not null);
        Assert.Equal(entries.Order(StringComparer.Ordinal), JsonAssert.Strings(step["affected"]).Order(StringComparer.Ordinal));
        Assert.Equal(entries.Length, (int)step["affectedCount"]!);
    }

    /// <summary>
    /// A component's field whose new rules stored values break (#289): the plan lists each published entry that embeds such a component
    /// once, in a list, on its own, in rich text or in another component, and the shared one, whichever keys the values are stored under.
    /// </summary>
    [Fact]
    public async Task A_components_field_with_new_rules_lists_the_entries_that_embed_it()
    {
        static void Before(JsonObject m)
        {
            Older(m);
            var status = EditedModel.Field(m, "landingPage", "status").DeepClone();
            OwnFields(m);
            var hero = SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray();
            hero.Add(status);
            hero.Add(TextField("note"));
            var lead = EditedModel.Field(m, "article", "feature").DeepClone();
            lead["key"] = "lead";
            lead["localized"] = false;
            SchemaPlanTests.Type(m, "faq")["fields"]!.AsArray().Add(lead);
        }
        static JsonObject Hero(string? status, string? note, string? key = null)
        {
            var hero = new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Ride", ["status"] = status, ["note"] = note } };
            if (key is not null)
            {
                hero["key"] = key;
            }
            return hero;
        }
        EditedModel.Use(Before);
        await using var first = await EditedModel.StartAsync();
        var (author, docs) = await Entries.DocsRootAsync(first);
        Task<string> Article(string slug, JsonObject extra) => Entries.CreateAndPublishAsync(first, Entries.Article(slug, slug, author, docs, extra: extra));
        var twice = await Article("twice", new JsonObject { ["sections"] = new JsonArray(Hero("live", "long enough", "a"), Hero("live", null, "b")), ["feature"] = Hero("live", "ok") });
        var single = await Article("single", new JsonObject { ["feature"] = Hero("live", "ok") });
        var nested = await Article("nested", new JsonObject { ["sections"] = new JsonArray(new JsonObject { ["type"] = "faq", ["key"] = "f", ["fields"] = new JsonObject { ["lead"] = Hero("live", "long enough") } }) });
        var richText = await Entries.CreateAndPublishAsync(first, Entries.LandingPage("rich", "Rich", "main", null, new JsonObject
        {
            ["content"] = new JsonObject
            {
                ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "component",
                    ["attrs"] = new JsonObject { ["componentType"] = "hero", ["key"] = "r", ["fields"] = new JsonObject { ["headline"] = "Ride", ["status"] = "live", ["note"] = "ok" } },
                }),
            },
        }));
        var shared = await Entries.CreateAndPublishAsync(first, new JsonObject
        {
            ["type"] = "hero", ["locale"] = "en", ["fields"] = new JsonObject { ["headline"] = "Shared", ["status"] = "live" },
        });
        await Article("refers", new JsonObject { ["sections"] = new JsonArray(new JsonObject { ["type"] = "hero", ["key"] = "s", ["ref"] = shared }) });
        await Article("fine", new JsonObject { ["sections"] = new JsonArray(Hero("draft", "ok", "a")) });

        // The fields and one that holds them are renamed, and nothing is published again; then [RenamedFrom] goes.
        static void Renamed(JsonObject m)
        {
            Before(m);
            Rename(EditedModel.Field(m, "hero", "status"), "state");
            Rename(EditedModel.Field(m, "article", "sections"), "blocks");
        }
        EditedModel.Use(Renamed);
        await using var second = await first.RestartAsync();
        EditedModel.Use(m =>
        {
            Renamed(m);
            EditedModel.Field(m, "hero", "state").Remove("renamedFrom");
            EditedModel.Field(m, "article", "blocks").Remove("renamedFrom");
            // In the same plan, the type and the other field and holder are renamed too.
            Rename(EditedModel.Field(m, "hero", "note"), "remark");
            Rename(EditedModel.Field(m, "article", "feature"), "lead");
            EditedModel.RenameType(m, "hero", "banner");
            var values = m["enums"]![0]!["values"]!.AsArray();
            values.Remove(values.Single(v => (string?)v == "live"));
            var remark = EditedModel.Field(m, "banner", "remark");
            remark["required"] = true;
            remark["nullable"] = false;
            remark["constraints"] = new JsonObject { ["maxLength"] = 5 };
            // Something to confirm, so the plan can be read before it is applied.
            SchemaPlanTests.Type(m, "landingPage")["fields"]!.AsArray().Remove(EditedModel.Field(m, "landingPage", "tagline"));
        });
        await using var host = await second.RestartAsync();

        var planned = await PlannedAsync(host);
        await SchemaPlanTests.ApplyAsync(host, allowDestructive: true);
        foreach (var steps in new[] { planned, await AppliedAsync(host) })
        {
            // One step for the enum and the constraint apiece, and one for being required.
            AssertAffected(steps, "alterField", "banner", "state", twice, single, nested, richText, shared);
            AssertAffected(steps, "alterField", "banner", "remark", twice, nested);
            AssertAffected(steps, "require", "banner", "remark", twice, shared);
        }
    }

    /// <summary>
    /// A type's own field renamed, in the same plan or an earlier one, and not published since: its published values are found under the
    /// earlier key, so a new rule lists the entries that break it and no others.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_renamed_field_with_new_rules_lists_the_entries_whose_values_break_them(bool inOnePlan)
    {
        static void Before(JsonObject m)
        {
            foreach (var key in new[] { "phone", "city", "badge" })
            {
                SchemaPlanTests.Type(m, "author")["fields"]!.AsArray().Add(TextField(key));
            }
        }
        static void Renamed(JsonObject m)
        {
            Before(m);
            Rename(EditedModel.Field(m, "author", "phone"), "mobile");
            Rename(EditedModel.Field(m, "author", "city"), "town");
            Rename(EditedModel.Field(m, "author", "badge"), "number");
        }
        EditedModel.Use(Before);
        await using var older = await EditedModel.StartAsync();
        async Task<string> Author(string name, string phone, string? city, string badge)
        {
            var author = Entries.Author(name);
            author["fields"]!["phone"] = phone;
            author["fields"]!["city"] = city;
            author["fields"]!["badge"] = badge;
            return await Entries.CreateAndPublishAsync(older, author);
        }
        var fine = await Author("Kari", "123", "Bergen", "7");
        var tooLong = await Author("Ola", "123456789", "Oslo", "8");
        var missing = await Author("Per", "123", null, "7");
        AroniaTestHost? between = null;
        if (!inOnePlan)
        {
            EditedModel.Use(Renamed);
            between = await older.RestartAsync();
        }
        EditedModel.Use(m =>
        {
            Renamed(m);
            EditedModel.Field(m, "author", "mobile")["constraints"] = new JsonObject { ["maxLength"] = 5 };
            EditedModel.Field(m, "author", "town")["required"] = true;
            EditedModel.Field(m, "author", "town")["nullable"] = false;
            EditedModel.Field(m, "author", "number")["constraints"] = new JsonObject { ["unique"] = true };
        });
        await using var host = await (between ?? older).RestartAsync();
        await using var _ = between;

        var steps = await AppliedAsync(host);
        AssertAffected(steps, "alterField", "author", "mobile", tooLong);
        AssertAffected(steps, "require", "author", "town", missing);
        AssertAffected(steps, "alterField", "author", "number", fine, missing);
    }

    /// <summary>Published values are read a page of entries at a time: a page of entries that were never published doesn't end it.</summary>
    [Fact]
    public async Task Entries_that_were_never_published_do_not_hide_published_ones_that_break_a_new_rule()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(older, Entries.Author("Kari"));
        for (var i = 0; i < 510; i++)
        {
            await Database.ExecuteAsync(older, "INSERT INTO aronia.entries (id, type, created_at, created_by) SELECT $1::uuid, type, created_at, created_by FROM aronia.entries WHERE id = $2::uuid",
                $"00000000-0000-0000-0000-{i:D12}", author);
        }
        EditedModel.Use(m => EditedModel.Field(m, "author", "name")["constraints"]!["maxLength"] = 2);
        await using var host = await older.RestartAsync();

        AssertAffected(await AppliedAsync(host), "alterField", "author", "name", author);
    }

    /// <summary>
    /// A localized field's published values: in the variants, and in the invariant part of a version from before the field was localized,
    /// which each variant reads until it sets its own.
    /// </summary>
    [Fact]
    public async Task A_field_localized_since_it_was_published_is_checked_as_its_variants_read_it()
    {
        static void Before(JsonObject m) => SchemaPlanTests.Type(m, "article")["fields"]!.AsArray().Add(TextField("aside"));
        static void Localized(JsonObject m)
        {
            Before(m);
            EditedModel.Field(m, "article", "aside")["localized"] = true;
        }
        EditedModel.Use(Before);
        await using var older = await EditedModel.StartAsync();
        var (author, docs) = await Entries.DocsRootAsync(older);
        var tooLong = await Entries.CreateAndPublishAsync(older, Entries.Article("long", "Long", author, docs, extra: new JsonObject { ["aside"] = "123456789" }));
        var missing = await Entries.CreateAndPublishAsync(older, Entries.Article("none", "None", author, docs));
        await Entries.CreateAndPublishAsync(older, Entries.Article("fine", "Fine", author, docs, extra: new JsonObject { ["aside"] = "123" }));
        EditedModel.Use(Localized);
        await using var between = await older.RestartAsync();
        EditedModel.Use(m =>
        {
            Localized(m);
            var aside = EditedModel.Field(m, "article", "aside");
            aside["constraints"] = new JsonObject { ["maxLength"] = 5 };
            aside["required"] = true;
            aside["nullable"] = false;
        });
        await using var host = await between.RestartAsync();

        var steps = await AppliedAsync(host);
        AssertAffected(steps, "alterField", "article", "aside", tooLong);
        AssertAffected(steps, "require", "article", "aside", missing, docs);
    }

    /// <summary>
    /// A plain object's field with new rules lists the published entries that break them, wherever the object is, and one whose kind
    /// changes is refused, as a type's field is (#288).
    /// </summary>
    [Fact]
    public async Task A_plain_objects_field_with_new_rules_lists_the_entries_and_a_kind_change_is_refused()
    {
        static void Before(JsonObject m)
        {
            ObjectModel(m, renamedMember: false);
            var label = ObjectField(m, "LinkItem", "label");
            label["required"] = false;
            label["nullable"] = true;
            label["constraints"] = new JsonObject();
        }
        EditedModel.Use(Before);
        await using var older = await EditedModel.StartAsync();
        var (page, article, _) = await LinksAsync(older);
        async Task<string> Linked(string slug, string? label) => await Entries.CreateAndPublishAsync(older, Entries.LandingPage(slug, slug, "main", page, new JsonObject
        {
            ["links"] = new JsonArray(new JsonObject { ["key"] = "l", ["fields"] = new JsonObject { ["label"] = label } }),
        }));
        var missing = await Linked("missing", null);
        await Linked("fine", "Fine");
        // Stored before a kind change was refused.
        var number = await Linked("number", "1");
        await Database.ExecuteAsync(older, "UPDATE aronia.versions SET data = replace(data::text, '\"label\": \"1\"', '\"label\": 1')::jsonb WHERE entry_id = $1::uuid", number);
        await Database.ExecuteAsync(older, "UPDATE aronia.versions SET data = replace(data::text, '\"label\":\"1\"', '\"label\":1')::jsonb WHERE entry_id = $1::uuid", number);

        EditedModel.Use(m =>
        {
            Before(m);
            RenameObjectField(m, "LinkItem", "label", "caption");
            RenameObject(m, "LinkItem", "NavLink");
            ObjectField(m, "NavLink", "caption")["kind"] = "boolean";
        });
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => older.RestartAsync());
        Assert.Contains("Change 'NavLink.caption' from text to boolean", refused.ToString(), StringComparison.Ordinal);

        EditedModel.Use(m =>
        {
            Before(m);
            RenameObjectField(m, "LinkItem", "label", "caption");
            RenameObject(m, "LinkItem", "NavLink");
            var caption = ObjectField(m, "NavLink", "caption");
            caption["required"] = true;
            caption["nullable"] = false;
            caption["constraints"] = new JsonObject { ["maxLength"] = 5 };
        });
        await using var host = await older.RestartAsync();

        var steps = await AppliedAsync(host);
        AssertAffected(steps, "alterField", "NavLink", "caption", page, article, number);
        AssertAffected(steps, "require", "NavLink", "caption", missing);
    }
}
