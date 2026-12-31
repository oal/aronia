using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Query;
using Aronia.Search;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Finding an entry by the titles of what it refers to (issue #863): [Searchable] on Ref&lt;T&gt; and Refs&lt;T&gt; at
/// any depth indexes the target's published title, in the referrer's locale fallback chain, only when the referrer's
/// visibility implies the target's. Titles stay out of snippets and vectors, and the index follows renames, moves,
/// visibility changes and drafts.
/// </summary>
public sealed class SearchReferenceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject RefField(string key, IEnumerable<string> targets, string? searchable = null, string kind = "ref") => JsonNode.Parse($$"""
        {
          "key": "{{key}}", "kind": "{{kind}}", "format": null, "required": false,
          "nullable": {{(kind == "ref" ? "true" : "false")}},
          "localized": false, "default": {{(kind == "ref" ? "null" : "[]")}},
          "constraints": {}, "builtIn": false,
          "targets": [{{string.Join(", ", targets.Select(t => $"\"{t}\""))}}]{{(searchable is null ? "" : $", \"searchable\": \"{searchable}\"")}}
        }
        """)!.AsObject();

    private static JsonArray Fields(JsonObject manifest, string type) =>
        type == "SeoMeta"
            ? manifest["objects"]!.AsArray().Single(o => (string?)o!["name"] == "SeoMeta")!["fields"]!.AsArray()
            : SchemaPlanTests.Type(manifest, type)["fields"]!.AsArray();

    private static void AddField(JsonObject manifest, string type, string key, IEnumerable<string> targets, string? searchable = null, string kind = "ref") =>
        Fields(manifest, type).Add(RefField(key, targets, searchable, kind));

    private static void ReferenceRules(JsonObject m)
    {
        EditedModel.Field(m, "article", "author")["searchable"] = "B";
        EditedModel.Field(m, "article", "tags")["searchable"] = "C";
        EditedModel.Field(m, "article", "related")["searchable"] = "D";
        AddField(m, "hero", "writer", ["author"], "C");
        AddField(m, "SeoMeta", "editor", ["author"], "D");
        AddField(m, "author", "favourite", ["tag"], "A");
    }

    private static async Task IndexAsync(AroniaTestHost host)
    {
        await host.WaitForEventsAsync(Ct);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
    }

    private static Task RebuildAsync(AroniaTestHost host) => host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);

    private static async Task<List<string>> IdsAsync(AroniaTestHost host, string url, Action<HttpRequestMessage>? configure = null)
    {
        var reply = await host.Query.GetJson(url, configure);
        Assert.True(reply.Status == HttpStatusCode.OK, $"{url}: {reply.Status} {reply.Body?.ToJsonString()}");
        return [.. reply.Json["items"]!.AsArray().Select(i => (string)i!["id"]!)];
    }

    private static async Task<List<string>> AuthoringIdsAsync(AroniaTestHost host, string url)
    {
        var reply = await host.Authoring.GetJson(url);
        Assert.True(reply.Status == HttpStatusCode.OK, $"{url}: {reply.Status} {reply.Body?.ToJsonString()}");
        return [.. reply.Json["items"]!.AsArray().Select(i => (string)i!["entry"]!["id"]!)];
    }

    /// <summary>Asserts that every entry's stored referenced-titles hash matches its documents now.</summary>
    private static async Task AssertCurrentAsync(AroniaTestHost host)
    {
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var fields = QueryEngine.SearchFields(engine.Schema);
        if (!fields.HasAnyReferences)
        {
            return;
        }
        var ids = new List<Guid>();
        await using var db = await TestDb.OpenAsync(host);
        await using var command = db.Command("SELECT id FROM aronia.entries ORDER BY id");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            ids.Add(reader.GetGuid(0));
        }
        var outdated = await host.Services.GetRequiredService<IStorage>().Query.FindOutdatedReferencedTitlesAsync(ids, fields, Ct);
        Assert.Empty(outdated);
    }

    private static JsonObject Tag(string label) => new() { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = label } };

    private static JsonObject Hero(string key, string headline, string? writer = null, string? page = null)
    {
        var fields = new JsonObject { ["headline"] = headline };
        if (writer is not null)
        {
            fields["writer"] = writer;
        }
        if (page is not null)
        {
            fields["page"] = page;
        }
        return new JsonObject { ["key"] = key, ["type"] = "hero", ["fields"] = fields };
    }

    private static JsonObject RichHero(string key, string headline, string? writer = null)
    {
        var fields = new JsonObject { ["headline"] = headline };
        if (writer is not null)
        {
            fields["writer"] = writer;
        }
        return new JsonObject
        {
            ["type"] = "component",
            ["attrs"] = new JsonObject { ["key"] = key, ["componentType"] = "hero", ["fields"] = fields },
        };
    }

    private static JsonObject Doc(params JsonNode[] blocks) => new()
    {
        ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray(blocks),
    };

    [Fact]
    public async Task A_reference_at_every_depth_is_found_by_its_targets_published_title()
    {
        EditedModel.Use(m =>
        {
            ReferenceRules(m);
            AddField(m, "article", "picture", ["author", "image"], "A");
        });
        await using var host = await EditedModel.StartAsync();
        var owner = await Entries.CreateAndPublishAsync(host, Entries.Author("Root Owner"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", owner));

        // Own Ref<T>.
        var ann = await Entries.CreateAndPublishAsync(host, Entries.Author("Ann Author"));
        var own = await Entries.CreateAndPublishAsync(host, Entries.Article("own", "Own", ann, parent: root, extra: new JsonObject { ["summary"] = "Own text" }));
        // Own Refs<T>.
        var bold = await Entries.CreateAndPublishAsync(host, Tag("Bold Tag"));
        var list = await Entries.CreateAndPublishAsync(host, Entries.Article("list", "List", owner, parent: root, extra: new JsonObject { ["tags"] = new JsonArray(bold) }));
        // A component's reference.
        var cam = await Entries.CreateAndPublishAsync(host, Entries.Author("Cam Component"));
        var component = await Entries.CreateAndPublishAsync(host, Entries.Article("component", "Component", owner, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(Hero("h1", "Embedded", writer: cam)),
        }));
        // A plain object's reference.
        var dan = await Entries.CreateAndPublishAsync(host, Entries.Author("Dan Object"));
        var plainObject = await Entries.CreateAndPublishAsync(host, Entries.Article("object", "Object", owner, parent: root, extra: new JsonObject
        {
            ["social"] = new JsonObject { ["editor"] = dan },
        }));
        // A reference inside a component embedded in rich text.
        var eve = await Entries.CreateAndPublishAsync(host, Entries.Author("Eve Rich"));
        var rich = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("rich", "Rich page", site: "main", extra: new JsonObject
        {
            ["content"] = Doc(RichHero("rh", "Rich hero", writer: eve)),
        }));
        // One level only: the author's own favourite tag is not indexed through the article.
        var deepTag = await Entries.CreateAndPublishAsync(host, Tag("Deep Secret"));
        var level = await Entries.CreateAndPublishAsync(host, Entries.Author("Level Author"));
        (await host.Authoring.PatchJson($"entries/{level}", new JsonObject { ["set"] = new JsonObject { ["favourite"] = deepTag } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{level}/publish")).Expect(HttpStatusCode.OK);
        var oneLevel = await Entries.CreateAndPublishAsync(host, Entries.Article("level", "Level", level, parent: root));
        // A shared component's reference stays out.
        var sharedWriter = await Entries.CreateAndPublishAsync(host, Entries.Author("Shared Writer"));
        var sharedHero = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Shared hero", ["writer"] = sharedWriter },
        });
        var sharedRef = await Entries.CreateAndPublishAsync(host, Entries.Article("shared-ref", "Shared ref", owner, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(new JsonObject { ["key"] = "s", ["type"] = "hero", ["sys"] = new JsonObject { ["ref"] = sharedHero } }),
        }));
        // An asset reached through a broad reference is skipped.
        var image = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["alt"] = "Zebra Asset Photo" } });
        var assetRef = await Entries.CreateAndPublishAsync(host, Entries.Article("asset-ref", "Asset ref", owner, parent: root, extra: new JsonObject { ["picture"] = image }));

        await IndexAsync(host);
        Assert.Equal([own], await IdsAsync(host, "search?site=docs&type=article&q=Ann%20Author"));
        Assert.Equal([list], await IdsAsync(host, "search?site=docs&type=article&q=Bold%20Tag"));
        Assert.Equal([component], await IdsAsync(host, "search?site=docs&type=article&q=Cam%20Component"));
        Assert.Equal([plainObject], await IdsAsync(host, "search?site=docs&type=article&q=Dan%20Object"));
        Assert.Equal([rich], await IdsAsync(host, "search?site=main&type=landingPage&q=Eve%20Rich"));
        Assert.Equal([oneLevel], await IdsAsync(host, "search?site=docs&type=article&q=Level%20Author"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Deep%20Secret"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Shared%20Writer"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Zebra%20Asset%20Photo"));
        // The target's title is in the weighted text, never in the snippet text kept for the entry.
        var snippetText = await Database.ScalarTextAsync(host, "SELECT snippet_text FROM aronia.search_documents WHERE entry_id = $1", Guid.Parse(own));
        Assert.DoesNotContain("Ann Author", snippetText ?? "", StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(await Database.ScalarTextAsync(host, "SELECT referenced_titles FROM aronia.search_documents WHERE entry_id = $1", Guid.Parse(own))));
        Assert.Equal("", await Database.ScalarTextAsync(host, "SELECT referenced_titles FROM aronia.search_documents WHERE entry_id = $1", Guid.Parse(image)));
        await AssertCurrentAsync(host);
        EditedModel.Use(_ => { });
    }

    private static async Task AddNbAsync(AroniaTestHost host, string id, JsonObject fields)
    {
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = fields })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
    }

    private static async Task<Action<HttpRequestMessage>> MemberAsync(AroniaTestHost host, string site = "docs")
    {
        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Member", ["site"] = site, ["groups"] = new JsonArray("members"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        return r =>
        {
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", "members");
        };
    }

    private static async Task SetVisibilityAsync(AroniaTestHost host, string entry, string visibility) =>
        (await host.Authoring.PostConfirmed($"entries/{entry}/visibility", new JsonObject { ["visibility"] = new JsonArray(visibility) })).Expect(HttpStatusCode.OK);

    private static Task<string?> IndexedAtAsync(AroniaTestHost host, string entry) =>
        Database.ScalarTextAsync(host, "SELECT CAST(indexed_at AS TEXT) FROM aronia.search_documents WHERE entry_id = $1", Guid.Parse(entry));

    [Fact]
    public async Task Titles_follow_renames_unpublish_delete_restore_and_leave_unchanged_referrers_alone()
    {
        EditedModel.Use(ReferenceRules);
        await using var host = await EditedModel.StartAsync();
        var owner = await Entries.CreateAndPublishAsync(host, Entries.Author("Owner"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "docs"));
        var target = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("target", "Original Title", site: "docs", parent: root));
        var source = await Entries.CreateAndPublishAsync(host, Entries.Article("one", "One", owner, parent: root, extra: new JsonObject
        {
            ["summary"] = "One own text", ["related"] = target,
        }));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Author Target"));
        var authored = await Entries.CreateAndPublishAsync(host, Entries.Article("authored", "Authored", author, parent: root, extra: new JsonObject { ["summary"] = "Authored text" }));

        await IndexAsync(host);
        Assert.Equal([source], await IdsAsync(host, "search?site=docs&type=article&q=Original%20Title"));
        Assert.Equal([authored], await IdsAsync(host, "search?site=docs&type=article&q=Author%20Target"));

        // A new title.
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Renamed Author" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{target}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Renamed Title" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{target}/publish")).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Equal([authored], await IdsAsync(host, "search?site=docs&type=article&q=Renamed%20Author"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Author%20Target"));
        Assert.Equal([source], await IdsAsync(host, "search?site=docs&type=article&q=Renamed%20Title"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Original%20Title"));
        await AssertCurrentAsync(host);

        // Unpublish and publish again (the optional reference to the page is allowed to stay).
        (await host.Authoring.PostJson($"entries/{target}/unpublish")).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Renamed%20Title"));
        await AssertCurrentAsync(host);
        (await host.Authoring.PostJson($"entries/{target}/publish")).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Equal([source], await IdsAsync(host, "search?site=docs&type=article&q=Renamed%20Title"));
        await AssertCurrentAsync(host);

        // Delete, restore (not live yet), then publish.
        (await host.Authoring.PostJson($"entries/{target}/delete")).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Renamed%20Title"));
        (await host.Authoring.PostJson($"entries/{target}/restore")).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Renamed%20Title"));
        (await host.Authoring.PostJson($"entries/{target}/publish")).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Equal([source], await IdsAsync(host, "search?site=docs&type=article&q=Renamed%20Title"));
        await AssertCurrentAsync(host);

        // An autosave of the target changes no published title, so the referrer isn't written again.
        var before = await IndexedAtAsync(host, source);
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["bio"] = "Draft bio only" } })).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Equal(before, await IndexedAtAsync(host, source));

        // A move of a target changes no title either.
        var panel = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("panel", "Panel", site: "docs", parent: root));
        var other = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("other", "Other", site: "docs", parent: root));
        var movable = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("movable", "Moved Target", site: "docs", parent: panel));
        var mover = await Entries.CreateAndPublishAsync(host, Entries.Article("mover", "Mover", owner, parent: root, extra: new JsonObject
        {
            ["summary"] = "Mover own text", ["related"] = movable,
        }));
        await IndexAsync(host);
        Assert.Equal([mover], await IdsAsync(host, "search?site=docs&type=article&q=Moved%20Target"));
        var moverBefore = await IndexedAtAsync(host, mover);
        (await Routes.MoveAsync(host, movable, new JsonObject { ["parent"] = other })).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Equal(moverBefore, await IndexedAtAsync(host, mover));
        Assert.Equal([mover], await IdsAsync(host, "search?site=docs&type=article&q=Moved%20Target"));
        await AssertCurrentAsync(host);
        EditedModel.Use(_ => { });
    }

    [Fact]
    public async Task Visibility_restricts_referenced_titles_for_every_reader()
    {
        EditedModel.Use(ReferenceRules);
        await using var host = await EditedModel.StartAsync();
        var owner = await Entries.CreateAndPublishAsync(host, Entries.Author("Owner"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "docs"));
        var member = await MemberAsync(host);
        var section = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("section", "Section", site: "docs", parent: root));
        var target = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("target", "Restricted Title", site: "docs", parent: section));
        var publicSource = await Entries.CreateAndPublishAsync(host, Entries.Article("public-source", "Public source", owner, parent: root, extra: new JsonObject
        {
            ["summary"] = "Public own text", ["related"] = target,
        }));
        var memberSource = await Entries.CreateAndPublishAsync(host, Entries.Article("member-source", "Member source", owner, parent: root, extra: new JsonObject
        {
            ["summary"] = "Member own text", ["related"] = target,
        }));
        await SetVisibilityAsync(host, memberSource, "members");
        await IndexAsync(host);
        // While the target is public, both referrers index its title; the reader sees only what it may read.
        Assert.Equal([publicSource], await IdsAsync(host, "search?site=docs&type=article&q=Restricted%20Title"));
        Assert.Equal(new[] { publicSource, memberSource }.Order().ToList(), (await IdsAsync(host, "search?site=docs&type=article&q=Restricted%20Title", member)).Order().ToList());

        // The target's page becomes members-only: the public referrer's title is dropped, the members referrer keeps it.
        await SetVisibilityAsync(host, section, "members");
        await IndexAsync(host);
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Restricted%20Title"));
        Assert.Equal([memberSource], await IdsAsync(host, "search?site=docs&type=article&q=Restricted%20Title", member));
        await AssertCurrentAsync(host);

        // A public target moved below a restricted page loses its title for every reader of the public referrer too.
        var vault = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("vault", "Vault", site: "docs", parent: root));
        await SetVisibilityAsync(host, vault, "members");
        var movable = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("movable", "Moved Title", site: "docs", parent: root));
        var mover = await Entries.CreateAndPublishAsync(host, Entries.Article("mover", "Mover", owner, parent: root, extra: new JsonObject
        {
            ["summary"] = "Mover own text", ["related"] = movable,
        }));
        await IndexAsync(host);
        Assert.Equal([mover], await IdsAsync(host, "search?site=docs&type=article&q=Moved%20Title"));
        (await Routes.MoveAsync(host, movable, new JsonObject { ["parent"] = vault })).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Moved%20Title"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Moved%20Title", member));
        await AssertCurrentAsync(host);
        EditedModel.Use(_ => { });
    }

    [Fact]
    public async Task A_drafted_reference_follows_the_targets_published_title()
    {
        EditedModel.Use(ReferenceRules);
        await using var host = await EditedModel.StartAsync();
        var owner = await Entries.CreateAndPublishAsync(host, Entries.Author("Owner"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", owner));
        var author = await Entries.CreateAsync(host, Entries.Author("Oldword"));
        var article = await Entries.CreateAsync(host, Entries.Article("draft-article", "Draft article", author, parent: root, extra: new JsonObject { ["summary"] = "Draft own text" }));
        await IndexAsync(host);
        var preview = PreviewTests.With(await PreviewTests.PreviewTokenAsync(host, "docs", shared: true));
        // The author isn't published: the draft article isn't found by its name.
        Assert.Empty(await AuthoringIdsAsync(host, "entries/search?site=docs&type=article&q=Oldword"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Oldword", preview));

        // First publish of the author: the draft referrer is found through reference_index, not the event tags.
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Equal([article], await AuthoringIdsAsync(host, "entries/search?site=docs&type=article&q=Oldword"));
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&type=article&q=Oldword", preview));
        await AssertCurrentAsync(host);

        // Renaming the published author updates the draft-only referrer too.
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Newword" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Empty(await AuthoringIdsAsync(host, "entries/search?site=docs&type=article&q=Oldword"));
        Assert.Equal([article], await AuthoringIdsAsync(host, "entries/search?site=docs&type=article&q=Newword"));
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&type=article&q=Newword", preview));
        await AssertCurrentAsync(host);
        EditedModel.Use(_ => { });
    }

    [Fact]
    public async Task Changeset_view_and_preview_stack_follow_a_referenced_title()
    {
        EditedModel.Use(ReferenceRules);
        await using var host = await EditedModel.StartAsync();
        var owner = await Entries.CreateAndPublishAsync(host, Entries.Author("Owner"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "docs"));
        var target = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("target", "Change Target", site: "docs", parent: root));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("base", "Base", owner, parent: root, extra: new JsonObject { ["summary"] = "Base own text" }));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["related"] = target })).Expect(HttpStatusCode.OK);
        var preview = PreviewTests.With(await PreviewTests.PreviewTokenAsync(host, "docs", shared: false, changeset));
        await IndexAsync(host);

        // Published content has no reference; the changeset's and its preview do.
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Change%20Target"));
        Assert.Equal([article], await AuthoringIdsAsync(host, $"entries/search?site=docs&type=article&changeset={changeset}&q=Change%20Target"));
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&type=article&q=Change%20Target", preview));

        // Renaming the target updates the changeset's draft search document.
        (await host.Authoring.PatchJson($"entries/{target}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Renamed Target" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{target}/publish")).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Empty(await AuthoringIdsAsync(host, $"entries/search?site=docs&type=article&changeset={changeset}&q=Change%20Target"));
        Assert.Equal([article], await AuthoringIdsAsync(host, $"entries/search?site=docs&type=article&changeset={changeset}&q=Renamed%20Target"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Change%20Target", preview));
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&type=article&q=Renamed%20Target", preview));
        await AssertCurrentAsync(host);
        EditedModel.Use(_ => { });
    }

    [Fact]
    public async Task A_hit_by_a_referenced_title_has_a_snippet_of_the_entries_own_text()
    {
        EditedModel.Use(ReferenceRules);
        await using var host = await EditedModel.StartAsync();
        var owner = await Entries.CreateAndPublishAsync(host, Entries.Author("Owner"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", owner));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Snippet Author"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("one", "One", author, parent: root, extra: new JsonObject { ["summary"] = "The start of the own text." }));
        await IndexAsync(host);
        foreach (var query in new[] { "q=Snippet%20Author", "q=Snippet%20Aut&prefix=true" })
        {
            var found = (await host.Query.GetJson($"search?site=docs&type=article&snippet=true&select=sys&{query}")).Expect(HttpStatusCode.OK).Json;
            var item = Assert.Single(found["items"]!.AsArray());
            Assert.Equal(article, (string?)item!["id"]);
            var snippet = item["meta"]!["snippet"]!.AsObject();
            Assert.StartsWith("The start of the own text.", (string)snippet["text"]!, StringComparison.Ordinal);
            Assert.Empty(snippet["matches"]!.AsArray());
            Assert.DoesNotContain("Snippet Author", (string)snippet["text"]!, StringComparison.Ordinal);
        }
        var authoring = await AuthoringIdsAsync(host, "entries/search?site=docs&type=article&q=Snippet%20Author");
        Assert.Equal([article], authoring);
        var searchReply = (await host.Authoring.GetJson("entries/search?site=docs&type=article&q=Snippet%20Author")).Expect(HttpStatusCode.OK).Json;
        var hit = Assert.Single(searchReply["items"]!.AsArray())!;
        var authoringSnippet = hit["snippet"]!;
        Assert.StartsWith("The start of the own text.", (string)authoringSnippet["text"]!, StringComparison.Ordinal);
        Assert.Empty(authoringSnippet["matches"]!.AsArray());
        Assert.Equal("The start of the own text.", await Database.ScalarTextAsync(host, "SELECT snippet_text FROM aronia.search_documents WHERE entry_id = $1", Guid.Parse(article)));
        EditedModel.Use(_ => { });
    }

    [Fact]
    public async Task A_shared_referrer_indexes_only_shared_targets()
    {
        EditedModel.Use(m =>
        {
            ReferenceRules(m);
            AddField(m, "hero", "page", ["article", "landingPage"], "A");
        });
        await using var host = await EditedModel.StartAsync();
        var sharedAuthor = await Entries.CreateAndPublishAsync(host, Entries.Author("Shared Target Author"));
        var docsPage = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("docs-page", "Site Page Title", site: "docs"));
        var sharedHero = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "hero",
            ["fields"] = new JsonObject { ["headline"] = "Shared hero entry", ["writer"] = sharedAuthor, ["page"] = docsPage },
        });
        await IndexAsync(host);
        Assert.Equal([sharedHero], await IdsAsync(host, "search?site=docs&type=hero&q=Shared%20Target%20Author"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=hero&q=Site%20Page%20Title"));
        await AssertCurrentAsync(host);
        EditedModel.Use(_ => { });
    }

    [Fact]
    public async Task Adding_and_changing_a_reference_attribute_rebuilds_the_index()
    {
        EditedModel.Use(m => EditedModel.Field(m, "article", "author")["searchable"] = "B");
        await using var first = await EditedModel.StartAsync();
        var owner = await Entries.CreateAndPublishAsync(first, Entries.Author("Owner"));
        var root = await Entries.CreateAndPublishAsync(first, Entries.LandingPage("home", "Home", site: "docs"));
        var target = await Entries.CreateAndPublishAsync(first, Entries.LandingPage("target", "Rebuild Target", site: "docs", parent: root));
        var article = await Entries.CreateAndPublishAsync(first, Entries.Article("one", "One", owner, parent: root, extra: new JsonObject { ["related"] = target }));
        await IndexAsync(first);
        Assert.Empty(await IdsAsync(first, "search?site=docs&type=article&q=Rebuild%20Target"));
        Assert.Equal([article], await IdsAsync(first, "search?site=docs&type=article&q=Owner"));

        // Add [Searchable] on the reference: schema.applied rebuilds the index without a republish.
        EditedModel.Use(m =>
        {
            EditedModel.Field(m, "article", "author")["searchable"] = "B";
            EditedModel.Field(m, "article", "related")["searchable"] = "D";
        });
        await using var second = await first.RestartAsync();
        await IndexAsync(second);
        Assert.Equal([article], await IdsAsync(second, "search?site=docs&type=article&q=Rebuild%20Target"));
        var hashD = await Database.ScalarTextAsync(second, "SELECT referenced_titles FROM aronia.search_documents WHERE entry_id = $1", Guid.Parse(article));
        Assert.False(string.IsNullOrEmpty(hashD));

        // A new weight changes the hash and rebuilds.
        EditedModel.Use(m =>
        {
            EditedModel.Field(m, "article", "author")["searchable"] = "B";
            EditedModel.Field(m, "article", "related")["searchable"] = "A";
        });
        await using var third = await second.RestartAsync();
        await IndexAsync(third);
        Assert.Equal([article], await IdsAsync(third, "search?site=docs&type=article&q=Rebuild%20Target"));
        Assert.NotEqual(hashD, await Database.ScalarTextAsync(third, "SELECT referenced_titles FROM aronia.search_documents WHERE entry_id = $1", Guid.Parse(article)));
        await AssertCurrentAsync(third);
        EditedModel.Use(_ => { });
    }

    [Fact]
    public async Task Removing_a_reference_attribute_alone_rebuilds_the_index()
    {
        // Different baseline from the adding test: the reference is searchable from the start, so its removal is the
        // only change the new model makes.
        EditedModel.Use(m =>
        {
            EditedModel.Field(m, "article", "author")["searchable"] = "B";
            EditedModel.Field(m, "article", "related")["searchable"] = "D";
        });
        await using var first = await EditedModel.StartAsync();
        var owner = await Entries.CreateAndPublishAsync(first, Entries.Author("Owner"));
        var root = await Entries.CreateAndPublishAsync(first, Entries.LandingPage("home", "Home", site: "docs"));
        var target = await Entries.CreateAndPublishAsync(first, Entries.LandingPage("target", "Rebuild Target", site: "docs", parent: root));
        var article = await Entries.CreateAndPublishAsync(first, Entries.Article("one", "One", owner, parent: root, extra: new JsonObject { ["related"] = target }));
        await IndexAsync(first);
        Assert.Equal([article], await IdsAsync(first, "search?site=docs&type=article&q=Rebuild%20Target"));

        EditedModel.Use(m =>
        {
            EditedModel.Field(m, "article", "author")["searchable"] = "B";
            EditedModel.Field(m, "article", "related").Remove("searchable");
        });
        await using var second = await first.RestartAsync();
        await IndexAsync(second);
        Assert.Equal([article], await IdsAsync(second, "search?site=docs&type=article&q=Owner"));
        Assert.Empty(await IdsAsync(second, "search?site=docs&type=article&q=Rebuild%20Target"));
        await AssertCurrentAsync(second);
        EditedModel.Use(_ => { });
    }

    [Fact]
    public async Task A_reference_field_with_a_visibility_is_never_indexed_for_any_reader()
    {
        EditedModel.Use(m =>
        {
            ReferenceRules(m);
            EditedModel.Field(m, "article", "related")["visibility"] = new JsonArray("members");
        });
        await using var host = await EditedModel.StartAsync();
        var owner = await Entries.CreateAndPublishAsync(host, Entries.Author("Owner"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "docs"));
        var target = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("target", "Hidden Target", site: "docs", parent: root));
        await Entries.CreateAndPublishAsync(host, Entries.Article("one", "One", owner, parent: root, extra: new JsonObject { ["related"] = target }));
        await IndexAsync(host);
        var member = await MemberAsync(host);
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Hidden%20Target"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Hidden%20Target", member));
        await AssertCurrentAsync(host);
        EditedModel.Use(_ => { });
    }

    [Fact]
    public async Task A_nested_reference_branch_that_requires_a_permission_is_never_indexed()
    {
        EditedModel.Use(m =>
        {
            ReferenceRules(m);
            EditedModel.Field(m, "article", "social")["requiresPermission"] = "SeoPermission";
        });
        await using var host = await EditedModel.StartAsync();
        var owner = await Entries.CreateAndPublishAsync(host, Entries.Author("Owner"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "docs"));
        var gated = await Entries.CreateAndPublishAsync(host, Entries.Author("Gated Author"));
        await Entries.CreateAndPublishAsync(host, Entries.Article("one", "One", owner, parent: root, extra: new JsonObject
        {
            ["social"] = new JsonObject { ["editor"] = gated },
        }));
        await IndexAsync(host);
        var member = await MemberAsync(host);
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Gated%20Author"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Gated%20Author", member));
        await AssertCurrentAsync(host);
        EditedModel.Use(_ => { });
    }

    [Fact]
    public async Task A_drafted_page_under_a_page_whose_visibility_changes_follows_it()
    {
        EditedModel.Use(ReferenceRules);
        await using var host = await EditedModel.StartAsync();
        var owner = await Entries.CreateAndPublishAsync(host, Entries.Author("Owner"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "docs"));
        var section = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("section", "Section", site: "docs", parent: root));
        var target = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("target", "Members Target", site: "docs", parent: root));
        await SetVisibilityAsync(host, target, "members");
        // A shared-draft page under the section, unplaced, referring to a members-only page.
        var drafted = await Entries.CreateAsync(host, Entries.Article("drafted", "Drafted page", owner, parent: section, extra: new JsonObject
        {
            ["summary"] = "Draft own text", ["related"] = target,
        }));
        // A second drafted page that exists only inside a changeset.
        var changeset = await Cs.CreateAsync(host);
        var inChangeset = await Entries.CreateAsync(host, Entries.Article("in-changeset", "Changeset page", owner, parent: section, extra: new JsonObject
        {
            ["summary"] = "Changeset own text", ["related"] = target,
        }).With("changeset", changeset));
        await IndexAsync(host);
        // The section and its drafted pages are public: nobody's visibility implies the members-only target's.
        Assert.Empty(await AuthoringIdsAsync(host, "entries/search?site=docs&type=article&q=Members%20Target"));
        Assert.Empty(await AuthoringIdsAsync(host, $"entries/search?site=docs&type=article&changeset={changeset}&q=Members%20Target"));
        await AssertCurrentAsync(host);

        // Making the section members-only re-projects its drafted pages; their new visibility now implies the target's.
        await SetVisibilityAsync(host, section, "members");
        await IndexAsync(host);
        Assert.Equal("members", await Database.ScalarTextAsync(host, "SELECT visibility FROM aronia.draft_documents WHERE entry_id = $1 LIMIT 1", Guid.Parse(drafted)));
        Assert.Equal([drafted], await AuthoringIdsAsync(host, "entries/search?site=docs&type=article&q=Members%20Target"));
        Assert.Contains(inChangeset, await AuthoringIdsAsync(host, $"entries/search?site=docs&type=article&changeset={changeset}&q=Members%20Target"));
        await AssertCurrentAsync(host);

        // Making the section public again drops the title for both drafted pages.
        await SetVisibilityAsync(host, section, "public");
        await IndexAsync(host);
        Assert.Empty(await AuthoringIdsAsync(host, "entries/search?site=docs&type=article&q=Members%20Target"));
        Assert.Empty(await AuthoringIdsAsync(host, $"entries/search?site=docs&type=article&changeset={changeset}&q=Members%20Target"));
        await AssertCurrentAsync(host);
        EditedModel.Use(_ => { });
    }

    [Fact]
    public async Task The_locale_fallback_chain_picks_the_targets_published_title()
    {
        EditedModel.Use(ReferenceRules);
        await using var host = await EditedModel.StartAsync();
        var owner = await Entries.CreateAndPublishAsync(host, Entries.Author("Owner"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", owner));
        await AddNbAsync(host, root, new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" });
        var tag = await Entries.CreateAndPublishAsync(host, Tag("English Tag Title"));
        var source = await Entries.CreateAndPublishAsync(host, Entries.Article("source", "Kilde", owner, parent: root, locale: "nb", extra: new JsonObject
        {
            ["summary"] = "Egen tekst", ["tags"] = new JsonArray(tag),
        }));
        await IndexAsync(host);
        // The nb referrer reads the target's title through nb -> en while the target is live only in en.
        Assert.Equal([source], await IdsAsync(host, "search?site=docs&locale=nb&type=article&q=English%20Tag%20Title"));
        Assert.Equal([source], await AuthoringIdsAsync(host, "entries/search?site=docs&locale=nb&type=article&q=English%20Tag%20Title"));
        // Once nb has its own document, nb's title is the one indexed, and en's no longer finds it in nb.
        await AddNbAsync(host, tag, new JsonObject { ["label"] = "Norsk Stikkord" });
        await IndexAsync(host);
        Assert.Empty(await IdsAsync(host, "search?site=docs&locale=nb&type=article&q=English%20Tag%20Title"));
        Assert.Equal([source], await IdsAsync(host, "search?site=docs&locale=nb&type=article&q=Norsk%20Stikkord"));
        await AssertCurrentAsync(host);
        EditedModel.Use(_ => { });
    }
}
