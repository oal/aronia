using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using static Aronia.IntegrationTests.RunningHostTests;

namespace Aronia.IntegrationTests;

/// <summary>
/// Nested fields only the applied model has, on a host on an older one (docs/spec/04-schema.md#applying-plans): a whole
/// value written there keeps them, takes them back as it read them, and goes by their rules.
/// </summary>
public sealed class OlderHostNestedFieldTests
{
    private const string Kari = "kari@example.com";
    private const string Ola = "ola@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonArray ObjectFields(JsonObject manifest, string name) =>
        manifest["objects"]!.AsArray().Single(o => (string?)o!["name"] == name)!["fields"]!.AsArray();

    private static JsonObject Extra(JsonObject manifest, string key, string? permission = null)
    {
        var field = (JsonObject)Field(manifest, "promo", "text").DeepClone();
        field["key"] = key;
        if (permission is not null)
        {
            field["requiresPermission"] = permission;
        }
        return field;
    }

    private static void AddCard(JsonObject manifest, string name, string key, string kind)
    {
        var field = (JsonObject)Field(manifest, "article", "social").DeepClone();
        field["key"] = key;
        field["kind"] = kind;
        field["object"] = "Card";
        field["nullable"] = kind == "object";
        field["default"] = kind == "object" ? null : new JsonArray();
        ObjectFields(manifest, name).Add((JsonNode)field);
    }

    /// <summary>The test model with an object type inside its others: a change to that one alone keeps the older model's host writing.</summary>
    private static void Older(JsonObject manifest)
    {
        var label = Extra(manifest, "label");
        manifest["objects"]!.AsArray().Add((JsonNode)new JsonObject { ["name"] = "Card", ["fields"] = new JsonArray(label) });
        AddCard(manifest, "SeoMeta", "card", "object");
        AddCard(manifest, "LinkItem", "cards", "objects");
    }

    /// <summary>The same, whose component types and inner object type each have a field more, some with a permission.</summary>
    private static void Newer(JsonObject manifest)
    {
        Older(manifest);
        foreach (var type in new[] { "hero", "faqItem", "promo" })
        {
            Fields(manifest, type).Add((JsonNode)Extra(manifest, "strap"));
        }
        Fields(manifest, "formInput").Add((JsonNode)Extra(manifest, "hint"));
        var token = Extra(manifest, "token");
        token["matchedInvariant"] = true;
        Fields(manifest, "formInput").Add((JsonNode)token);
        var audit = (JsonObject)Field(manifest, "form", "summary").DeepClone();
        audit["key"] = "audit";
        Fields(manifest, "form").Add((JsonNode)audit);
        Fields(manifest, "hero").Add((JsonNode)Extra(manifest, "campaign", "SeoPermission"));
        ObjectFields(manifest, "Card").Add((JsonNode)Extra(manifest, "badge", "SeoPermission"));
    }

    private sealed record Hosts(AroniaTestHost First, AroniaTestHost Host, AroniaTestHost Newer) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Newer.DisposeAsync();
            await Host.DisposeAsync();
            await First.DisposeAsync();
        }
    }

    private static async Task<Hosts> StartAsync()
    {
        var access = new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Ola}:Roles:1"] = "seo",
            ["Aronia:Access:Roles:seo:0"] = "SeoPermission",
        };
        var first = await AroniaTestHost.StartAsync<Versioned>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: access);
        var host = await Versioned.StartAsync(first, "sha256:older", Older);
        var newer = await Versioned.StartAsync(first, "sha256:newer", Newer);
        await FollowAsync(host);
        var registry = host.Services.GetRequiredService<SchemaRegistry>();
        Assert.Equal((true, false), (registry.IsOlder, registry.IsOutdated));
        return new Hosts(first, host, newer);
    }

    private static Task<T> AsAsync<T>(AroniaTestHost host, string user, IOperation<T> operation) =>
        host.Executor.ExecuteAsync(operation, new ExecutionOptions(Actor.ForUser(user, host.Services.GetRequiredService<AccessOptions>(), ["content:read", "content:write"])), Ct);

    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    private static JsonObject Text(string text) => Json($$"""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "{{text}}" } ] } ] }""");

    private const string Sections = """
        [
          { "key": "h1", "type": "hero", "fields": { "headline": "One", "strap": "Strap one", "campaign": "Spring" } },
          { "key": "f1", "type": "faq", "fields": { "items": [ { "key": "q1", "type": "faqItem", "fields": { "question": "Why?", "answer": null, "strap": "Strap two" } } ] } }
        ]
        """;

    private static async Task<EntryRef> ArticleAsync(AroniaTestHost newer)
    {
        var author = (await newer.ExecuteAsync(new CreateEntry { Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Kari" } })).Entry.Id;
        await newer.PublishAsync(author);
        var sections = JsonNode.Parse(Sections)!;
        sections[1]!["fields"]!["items"]![0]!["fields"]!["answer"] = Text("Because.");
        var article = await newer.ExecuteAsync(new CreateEntry
        {
            Type = "article", Site = "docs", Locale = "en", Target = "shared",
            Fields = new JsonObject
            {
                ["slug"] = "first", ["heading"] = "First", ["publishedOn"] = "2026-01-02", ["author"] = new JsonObject { ["id"] = author.ToString() },
                ["sections"] = sections,
                ["feature"] = Json("""{ "key": "x1", "type": "hero", "fields": { "headline": "Big", "strap": "Strap three" } }"""),
                ["social"] = Json("""{ "title": "Shared", "card": { "label": "Card", "badge": "Gold" } }"""),
            },
        });
        return new EntryRef(article.Entry.Id);
    }

    private static async Task<EntryRef> LandingPageAsync(AroniaTestHost newer)
    {
        var body = Text("Before");
        body["content"]!.AsArray().Add((JsonNode)Json("""{ "type": "component", "attrs": { "key": "r1", "componentType": "hero", "fields": { "headline": "Inside", "strap": "Strap four" } } }"""));
        var page = Entries.LandingPage("home", site: "main", extra: new JsonObject
        {
            ["content"] = body,
            ["links"] = JsonNode.Parse("""[ { "key": "l1", "fields": { "label": "One", "cards": [ { "key": "c1", "fields": { "label": "A", "badge": "New" } } ] } }, { "key": "l2", "fields": { "label": "Two", "cards": [ { "key": "c2", "fields": { "label": "B", "badge": "Hot" } } ] } } ]"""),
            ["promos"] = JsonNode.Parse("""[ { "key": "p1", "type": "promo", "fields": { "text": "Sale", "strap": "Strap five" } } ]"""),
        });
        return new EntryRef(Guid.Parse((await Entries.CreateAsync(newer, page))));
    }

    private static async Task<JsonObject> FieldsAsync(AroniaTestHost host, EntryRef entry) =>
        (await host.ExecuteAsync(new GetEntry { Entry = entry, Locale = "en" })).Fields;

    private static Task<EntryWriteResult> SetAsync(AroniaTestHost host, EntryRef entry, JsonObject set, string user = Kari, string? locale = "en") =>
        AsAsync(host, user, new UpdateEntry { Entry = entry, Locale = locale, Target = "shared", Set = set });

    private static string? At(JsonNode? node, params object[] path) =>
        (string?)path.Aggregate(node, (n, step) => step is int i ? n![i] : n![(string)step]);

    [Fact]
    public async Task A_whole_value_keeps_the_nested_fields_it_leaves_out()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var hosts = await StartAsync();
        var (_, host, newer) = hosts;
        var article = await ArticleAsync(newer);
        await SetAsync(host, article, new JsonObject
        {
            ["sections"] = new JsonArray(
                Json("""{ "key": "f1", "type": "faq", "fields": { "items": [ { "key": "q1", "type": "faqItem", "fields": { "question": "Why not?" } }, { "key": "q2", "type": "faqItem", "fields": { "question": "New" } } ] } }"""),
                Json("""{ "key": "h1", "type": "hero", "fields": { "headline": "Two" } }""")),
            ["feature"] = Json("""{ "key": "x1", "type": "hero", "fields": { "headline": "Bigger" } }"""),
            ["social"] = Json("""{ "title": "Changed", "card": { "label": "Other" } }"""),
        });
        var fields = await FieldsAsync(newer, article);
        Assert.Equal(("Why not?", "Strap two"), (At(fields, "sections", 0, "fields", "items", 0, "fields", "question"), At(fields, "sections", 0, "fields", "items", 0, "fields", "strap")));
        Assert.Null(At(fields, "sections", 0, "fields", "items", 1, "fields", "strap"));
        Assert.Equal(("Two", "Strap one", "Spring"),
            (At(fields, "sections", 1, "fields", "headline"), At(fields, "sections", 1, "fields", "strap"), At(fields, "sections", 1, "fields", "campaign")));
        Assert.Equal(("Bigger", "Strap three"), (At(fields, "feature", "fields", "headline"), At(fields, "feature", "fields", "strap")));
        Assert.Equal(("Changed", "Other", "Gold"), (At(fields, "social", "title"), At(fields, "social", "card", "label"), At(fields, "social", "card", "badge")));

        // Another type of component under the key, and an item with a key of its own, are new ones.
        await SetAsync(host, article, new JsonObject
        {
            ["sections"] = new JsonArray(Json("""{ "key": "h2", "type": "hero", "fields": { "headline": "Two" } }"""), Json("""{ "key": "f1", "type": "hero", "fields": { "headline": "Three" } }""")),
        });
        fields = await FieldsAsync(newer, article);
        Assert.Null(At(fields, "sections", 0, "fields", "strap"));
        Assert.Null(At(fields, "sections", 1, "fields", "strap"));

        var page = await LandingPageAsync(newer);
        var read = await FieldsAsync(host, page);
        read["content"]!["content"]![1]!["attrs"]!["fields"]!.AsObject().Remove("strap");
        read["content"]!["content"]![1]!["attrs"]!["fields"]!["headline"] = "Within";
        // (Moving an item to another list writes its fields there, which takes their permissions as on the newer host.)
        await SetAsync(host, page, new JsonObject
        {
            ["content"] = read["content"]!.DeepClone(),
            ["links"] = JsonNode.Parse("""[ { "key": "l2", "fields": { "label": "Second", "cards": [ { "key": "c2", "fields": { "label": "C" } }, { "key": "c1", "fields": { "label": "A" } } ] } } ]"""),
            ["promos[k:p1]"] = Json("""{ "type": "promo", "fields": { "text": "Sold" } }"""),
        }, Ola, locale: null);
        fields = await FieldsAsync(newer, page);
        Assert.Equal(("Within", "Strap four"), (At(fields, "content", "content", 1, "attrs", "fields", "headline"), At(fields, "content", "content", 1, "attrs", "fields", "strap")));
        // One moved in from another list is the same item.
        Assert.Equal(("Hot", "New"), (At(fields, "links", 0, "fields", "cards", 0, "fields", "badge"), At(fields, "links", 0, "fields", "cards", 1, "fields", "badge")));
        Assert.Equal(("Sold", "Strap five"), (At(fields, "promos", 0, "fields", "text"), At(fields, "promos", 0, "fields", "strap")));
    }

    [Fact]
    public async Task What_was_read_is_taken_back_and_another_value_for_an_unknown_field_is_refused()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var hosts = await StartAsync();
        var (_, host, newer) = hosts;
        var article = await ArticleAsync(newer);
        var page = await LandingPageAsync(newer);
        foreach (var (entry, locale, keys) in new[] { (article, (string?)"en", new[] { "sections", "feature", "social" }), (page, null, ["content", "links", "promos"]) })
        {
            JsonObject Only(JsonObject fields) => new([.. keys.Select(k => KeyValuePair.Create(k, fields[k]?.DeepClone()))]);
            var before = await FieldsAsync(newer, entry);
            Assert.True((await SetAsync(host, entry, Only(await FieldsAsync(host, entry)), locale: locale)).Unchanged);
            Assert.True(JsonNode.DeepEquals(before, await FieldsAsync(newer, entry)));
        }

        // Edited beside what it doesn't know, through a list operation too.
        var read = await FieldsAsync(host, article);
        read["sections"]![0]!["fields"]!["headline"] = "Edited";
        await SetAsync(host, article, new JsonObject { ["sections"] = read["sections"]!.DeepClone() });
        await AsAsync(host, Kari, new UpdateEntry { Entry = article, Locale = "en", Target = "shared", Ops = [new FieldOp("move", "sections", Key: "h1", After: "f1")] });
        var fields = await FieldsAsync(newer, article);
        Assert.Equal(("Edited", "Strap one", "Spring"),
            (At(fields, "sections", 1, "fields", "headline"), At(fields, "sections", 1, "fields", "strap"), At(fields, "sections", 1, "fields", "campaign")));

        async Task RefusedAsync(JsonObject set, string pointer)
        {
            var refused = await Assert.ThrowsAsync<ProblemException>(() => SetAsync(host, article, set, Ola));
            Assert.Equal("unknownField", refused.Problem.Reason);
            Assert.Equal(pointer, refused.Problem.Errors.Single().Pointer);
        }
        read = await FieldsAsync(host, article);
        read["sections"]![1]!["fields"]!["strap"] = "Another";
        await RefusedAsync(new JsonObject { ["sections"] = read["sections"]!.DeepClone() }, "/fields/sections/1/fields/strap");
        await RefusedAsync(new JsonObject { ["sections"] = new JsonArray(Json("""{ "key": "h9", "type": "hero", "fields": { "headline": "New", "strap": "Strap one" } }""")) }, "/fields/sections/0/fields/strap");
        await RefusedAsync(new JsonObject { ["social"] = Json("""{ "title": "Shared", "card": { "label": "Card", "other": "x" } }""") }, "/fields/social/card/other");
        // Values of other shapes are the normaliser's to refuse.
        foreach (var odd in new[] { """[1, null, "x"]""", """[{ "key": 1, "type": 2, "fields": [] }]""", """[{ "type": "hero", "fields": { "headline": { "a": 1 } } }]""" })
        {
            await Assert.ThrowsAsync<ProblemException>(() => SetAsync(host, article, new JsonObject { ["sections"] = JsonNode.Parse(odd) }));
        }
        await Assert.ThrowsAsync<ProblemException>(() => SetAsync(host, page, new JsonObject { ["content"] = Json("""{ "type": "doc", "content": [ { "type": 3 }, 4, { "type": "component", "attrs": 5 } ] }""") }, locale: null));
    }

    [Fact]
    public async Task An_unknown_fields_permission_is_asked_for_as_on_the_newer_host()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var hosts = await StartAsync();
        var (_, host, newer) = hosts;
        var article = await ArticleAsync(newer);
        foreach (var on in new[] { newer, host })
        {
            foreach (var set in new[] { new JsonObject { ["social"] = null }, new JsonObject { ["social.card"] = null }, new JsonObject { ["social"] = Json("""{ "title": "Shared", "card": null }""") } })
            {
                var refused = await Assert.ThrowsAsync<ProblemException>(() => SetAsync(on, article, set));
                Assert.Equal("missingPermission", refused.Problem.Reason);
                Assert.Contains("article.social.card.badge", refused.Problem.Detail!, StringComparison.Ordinal);
            }
        }
        // Left out, the object is no write of what is in it: the newer host keeps the value. The older one doesn't know that
        // it is protected, only that the object it is in would go, so it refuses.
        var leftOut = new JsonObject { ["social"] = Json("""{ "title": "Shared" }""") };
        Assert.Equal("missingPermission", (await Assert.ThrowsAsync<ProblemException>(() => SetAsync(host, article, leftOut))).Problem.Reason);
        var badge = At(await FieldsAsync(newer, article), "social", "card", "badge");
        Assert.NotNull(badge);
        await SetAsync(newer, article, leftOut);
        Assert.Equal(badge, At(await FieldsAsync(newer, article), "social", "card", "badge"));
        // An item removed writes none of its fields.
        await SetAsync(host, article, new JsonObject { ["sections"] = new JsonArray() });
        await SetAsync(host, article, new JsonObject { ["social"] = null }, Ola);
        Assert.Null((await FieldsAsync(newer, article))["social"]);
    }

    [Fact]
    public async Task A_version_and_a_published_value_bring_their_nested_fields_back()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var hosts = await StartAsync();
        var (_, host, newer) = hosts;
        var article = await ArticleAsync(newer);
        await newer.ExecuteAsync(new CheckpointDraft { Entry = article, Locale = "en", Target = "shared" });
        var version = (await newer.ExecuteAsync(new ListVersions { Entry = article, Locale = "en" })).Items.First().Id;
        var before = await FieldsAsync(newer, article);
        var edited = (JsonArray)before["sections"]!.DeepClone();
        edited[0]!["fields"]!["strap"] = "Later";
        edited.RemoveAt(1);
        await newer.ExecuteAsync(new UpdateEntry { Entry = article, Locale = "en", Target = "shared", Set = new JsonObject { ["sections"] = edited.DeepClone() } });

        await AsAsync(host, Kari, new RestoreVersion { Entry = article, Version = version, Target = "shared" });
        Assert.True(JsonNode.DeepEquals(before["sections"], (await FieldsAsync(newer, article))["sections"]));

        // One whose value takes a permission is refused to whoever lacks it, as on the newer host.
        edited[0]!["fields"]!["campaign"] = "Autumn";
        await newer.ExecuteAsync(new UpdateEntry { Entry = article, Locale = "en", Target = "shared", Set = new JsonObject { ["sections"] = edited.DeepClone() } });
        foreach (var on in new[] { newer, host })
        {
            var refused = await Assert.ThrowsAsync<ProblemException>(() => AsAsync(on, Kari, new RestoreVersion { Entry = article, Version = version, Target = "shared" }));
            Assert.Equal("missingPermission", refused.Problem.Reason);
            Assert.Contains("sections[k:h1].campaign", refused.Problem.Detail!, StringComparison.Ordinal);
        }
        await AsAsync(host, Ola, new RestoreVersion { Entry = article, Version = version, Target = "shared" });
        Assert.True(JsonNode.DeepEquals(before["sections"], (await FieldsAsync(newer, article))["sections"]));

        // A conflict resolved with the published value.
        await newer.PublishAsync(article.Id);
        var changeset = (await newer.ExecuteAsync(new CreateChangeset { Title = "Sections" })).Id;
        await newer.ExecuteAsync(new UpdateEntry { Entry = article, Locale = "en", Changeset = changeset, Set = new JsonObject { ["sections[k:h1].strap"] = "Mine" } });
        await newer.ExecuteAsync(new UpdateEntry { Entry = article, Locale = "en", Target = "shared", Set = new JsonObject { ["sections[k:h1].strap"] = "Theirs" } });
        await newer.PublishAsync(article.Id);
        await AsAsync(host, Kari, new ResolveConflicts { Entry = article, Locale = "en", Changeset = changeset, Resolutions = [new ConflictResolution("sections", "theirs")] });
        var resolved = await newer.ExecuteAsync(new GetEntry { Entry = article, Locale = "en", Changeset = changeset });
        Assert.Equal("Theirs", At(resolved.Fields, "sections", 0, "fields", "strap"));
    }

    [Fact]
    public async Task A_matched_list_carry_keeps_the_nested_fields_only_the_applied_model_knows()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var hosts = await StartAsync();
        var (_, host, newer) = hosts;
        static JsonObject Input(string key, string label, string? hint) => new()
        {
            ["key"] = key,
            ["type"] = "formInput",
            ["fields"] = new JsonObject { ["label"] = label, ["name"] = "inv-" + key, ["hint"] = hint },
        };
        var created = (await newer.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Input("a", "A en", "Hint en")) },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await newer.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "A nb", "Hint nb")) },
        })).Expect(HttpStatusCode.Created);

        // The older host adds an item and changes an invariant value; the newer model's field keeps each language's value.
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["set"] = new JsonObject { ["inputs[k:a].name"] = "inv-a2" },
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = JsonNode.Parse("""{ "key": "b", "type": "formInput", "fields": { "label": "B en", "name": "inv-b" } }""") }),
        })).Expect(HttpStatusCode.OK);

        var nb = (await newer.Authoring.GetJson($"entries/{id}?locale=nb")).Expect(HttpStatusCode.OK).Json;
        var nbKeys = nb["fields"]!["inputs"]!.AsArray().Select(i => (string?)i!["key"]).ToArray();
        Assert.Equal(new string?[] { "a", "b" }, nbKeys);
        Assert.Equal(("A nb", "inv-a2", "Hint nb"), (At(nb["fields"], "inputs", 0, "fields", "label"), At(nb["fields"], "inputs", 0, "fields", "name"), At(nb["fields"], "inputs", 0, "fields", "hint")));
        Assert.Equal((null, "inv-b", null), (At(nb["fields"], "inputs", 1, "fields", "label"), At(nb["fields"], "inputs", 1, "fields", "name"), At(nb["fields"], "inputs", 1, "fields", "hint")));
        var en = (await newer.Authoring.GetJson($"entries/{id}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Hint en", At(en["fields"], "inputs", 0, "fields", "hint"));
        Assert.Null(At(en["fields"], "inputs", 1, "fields", "hint"));
    }

    [Fact]
    public async Task A_matched_list_carry_does_not_copy_unknown_language_fields_but_carries_unknown_invariant_ones()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var hosts = await StartAsync();
        var (_, host, newer) = hosts;
        static JsonObject Input(string? label, string? hint, string? token) => new()
        {
            ["key"] = "a",
            ["type"] = "formInput",
            ["fields"] = new JsonObject { ["label"] = label, ["name"] = "inv-a", ["hint"] = hint, ["token"] = token },
        };
        var created = (await newer.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Input("A en", "Hint en", "Tok en")) },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;

        // A new language copies the unknown invariant field with the item shape, not the unknown language field.
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["target"] = "shared", ["fields"] = new JsonObject { ["title"] = "Skjema" },
        })).Expect(HttpStatusCode.Created);
        var nb = (await newer.Authoring.GetJson($"entries/{id}?locale=nb")).Expect(HttpStatusCode.OK).Json;
        var item = nb["fields"]!["inputs"]![0]!;
        Assert.Equal("Tok en", (string?)item["fields"]!["token"]);
        Assert.Null((string?)item["fields"]!["hint"]);
        Assert.Null((string?)item["fields"]!["label"]);

        // A new item in another language whose list lacks it: an invariant unknown field carries, a language one does not.
        var storage = host.Services.GetRequiredService<Storage.IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var draft = (await session.Content.GetSharedDraftsAsync(Guid.Parse(id), Ct)).Single(d => d.Locale == "nb");
            var data = (JsonObject)draft.Data.DeepClone();
            data["inputs"] = new JsonArray();
            await session.Content.SaveDraftAsync(draft with { Data = data }, Ct);
            await session.CommitAsync(Ct);
        }
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["inputs[k:a].name"] = "inv-a2" },
        })).Expect(HttpStatusCode.OK);
        nb = (await newer.Authoring.GetJson($"entries/{id}?locale=nb")).Expect(HttpStatusCode.OK).Json;
        item = nb["fields"]!["inputs"]![0]!;
        Assert.Equal(("Tok en", null, null), ((string?)item["fields"]!["token"], (string?)item["fields"]!["hint"], (string?)item["fields"]!["label"]));
    }

    [Fact]
    public async Task A_writer_checkpoint_keeps_top_level_fields_only_the_newer_model_knows()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var hosts = await StartAsync();
        var (_, host, newer) = hosts;
        var created = (await newer.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["audit"] = "Audit value",
                ["inputs"] = new JsonArray(JsonNode.Parse("""{ "key": "a", "type": "formInput", "fields": { "label": "A en", "name": "inv-a" } }""")),
            },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }),
        })).Expect(HttpStatusCode.OK);

        var storage = host.Services.GetRequiredService<Storage.IStorage>();
        await using var session = await storage.BeginAsync(Ct);
        var versions = await session.Content.ListVersionsAsync(Guid.Parse(id), "en", "checkpoint", Guid.Empty, null, 50, Ct);
        var full = versions.Count == 0 ? [] : await session.Content.GetVersionsAsync([.. versions.Select(v => v.Id)], Ct);
        Assert.Contains(full, v => v.Data["audit"] is JsonValue value && value.GetValue<string>() == "Audit value");
    }

    [Fact]
    public async Task A_copy_has_the_nested_fields_of_its_source()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var hosts = await StartAsync();
        var (_, host, newer) = hosts;
        var page = await LandingPageAsync(newer);
        var copy = (await host.ExecuteAsync(new DuplicateEntry { Entry = page, Target = "shared" })).Entry.Id;
        var (from, to) = (await FieldsAsync(newer, page), await FieldsAsync(newer, new EntryRef(copy)));
        Assert.All(["content", "links", "promos"], key => Assert.True(JsonNode.DeepEquals(from[key], to[key]), key));
    }
}
