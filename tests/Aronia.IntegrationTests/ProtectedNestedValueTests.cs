using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Schema;
using Aronia.Testing;
using static Aronia.IntegrationTests.RunningHostTests;

namespace Aronia.IntegrationTests;

/// <summary>
/// A nested field with <c>[RequiresPermission]</c> that a whole value leaves out keeps the value the write starts from when
/// the writer may not change it, and takes its default when they may (docs/spec/09-security.md#permissions): in plain
/// objects, lists of them, component lists and rich text, in the shared draft, a changeset, and one that forks the shared
/// draft with the write.
/// </summary>
public sealed class ProtectedNestedValueTests
{
    private const string Kari = "kari@example.com";
    private const string Limited = "limited@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The test model with a protected text field <c>badge</c> in the hero and FAQ item components and in the links' plain object, and a plain object <c>meta</c> like <c>social</c> in the hero.</summary>
    private sealed class Guarded : IContentModel
    {
        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
            var badge = (JsonObject)Field(manifest, "author", "handle").DeepClone();
            badge["key"] = "badge";
            badge["localized"] = false;
            badge["requiresPermission"] = "SeoPermission";
            foreach (var fields in new[] { Fields(manifest, "hero"), Fields(manifest, "faqItem"),
                manifest["objects"]!.AsArray().Single(o => ((string)o!["name"]!).EndsWith("LinkItem", StringComparison.OrdinalIgnoreCase))!["fields"]!.AsArray() })
            {
                fields.Add(badge.DeepClone());
            }
            var meta = (JsonObject)Field(manifest, "article", "social").DeepClone();
            meta["key"] = "meta";
            meta["localized"] = false;
            Fields(manifest, "hero").Add(meta);
            manifest["hash"] = "sha256:guarded0000000000000000000000";
            var model = TestModel.TestModel.Model;
            return new ContentModel(manifest.ToJsonString(), "sha256:guarded0000000000000000000000", model.Types, model.Sites);
        }
    }

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<Guarded>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity(), configuration: new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Limited}:Roles:0"] = "editor",
            ["Aronia:Access:Roles:seoOnly:0"] = "SeoPermission",
        });

    private static async Task<HttpClient> ClientAsync(AroniaTestHost host, string user) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(user, user, ["content:read", "content:write"], Ct));

    private static JsonObject Item(string key, string field, string text, string? badge = null, string? type = null)
    {
        var fields = new JsonObject { [field] = text };
        if (badge is not null)
        {
            fields["badge"] = badge;
        }
        var item = new JsonObject { ["key"] = key, ["fields"] = fields };
        if (type is not null)
        {
            item["type"] = type;
        }
        return item;
    }

    private static JsonObject Hero(string key, string headline, string? badge = null) => Item(key, "headline", headline, badge, "hero");

    private static JsonObject Faq(string question, string? badge = null)
    {
        var item = Item("q", "question", question, badge, "faqItem");
        return new JsonObject { ["key"] = "f", ["type"] = "faq", ["fields"] = new JsonObject { ["items"] = new JsonArray(item) } };
    }

    private static JsonObject Doc(string headline, string? badge = null)
    {
        var attrs = Hero("h", headline, badge);
        attrs.Remove("type");
        attrs["componentType"] = "hero";
        return new JsonObject
        {
            ["type"] = "doc",
            ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
            ["content"] = new JsonArray(new JsonObject { ["type"] = "component", ["attrs"] = attrs }),
        };
    }

    private static JsonObject Social(string title, bool? noIndex = null)
    {
        var social = new JsonObject { ["title"] = title };
        if (noIndex is not null)
        {
            social["noIndex"] = noIndex;
        }
        return social;
    }

    /// <summary>
    /// An article never published whose shared draft holds protected values everywhere, and where to write it:
    /// <c>shared</c>, <c>fork</c> (a changeset without a draft of it) or <c>drafted</c> (one that has the shared draft's).
    /// </summary>
    private static async Task<(string Entry, string? Changeset)> ArticleAsync(AroniaTestHost host, string where)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("guide", "Guide", author, parent: root, extra: new JsonObject
        {
            ["social"] = Social("T", true),
            ["sections"] = new JsonArray(Hero("a", "A", "Gold"), Hero("b", "B"), Faq("Q", "Silver")),
        }));
        return (article, await TargetAsync(host, article, where));
    }

    private static async Task<string?> TargetAsync(AroniaTestHost host, string entry, string where)
    {
        if (where == "shared")
        {
            return null;
        }
        var changeset = await Cs.CreateAsync(host);
        if (where == "drafted")
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = entry, ["from"] = "shared" })).Expect(HttpStatusCode.OK);
        }
        return changeset;
    }

    private static Task<Reply> SetAsync(HttpClient client, string entry, string? changeset, JsonObject set, string? locale = "en")
    {
        var body = new JsonObject { ["set"] = set };
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        if (locale is not null)
        {
            body["locale"] = locale;
        }
        return client.PatchJson($"entries/{entry}", body);
    }

    private static async Task<JsonNode> FieldsAsync(AroniaTestHost host, string entry, string? changeset, string? locale = "en") =>
        (await Cs.EntryAsync(host, entry, changeset, locale))["fields"]!;

    [Theory, InlineData("shared"), InlineData("fork"), InlineData("drafted")]
    public async Task A_protected_value_left_out_of_a_plain_object_is_kept(string where)
    {
        await using var host = await StartAsync();
        using var kari = await ClientAsync(host, Kari);
        var (article, changeset) = await ArticleAsync(host, where);

        // Another value is refused, in a message that doesn't tell the one there; so is clearing the object where it shows it.
        // A nested path starts from the shared draft's object, so it is one in a fork too.
        (await SetAsync(kari, article, changeset, new JsonObject { ["social.noIndex"] = false })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        if (where != "fork")
        {
            (await SetAsync(kari, article, changeset, new JsonObject { ["social"] = Social("T2", false) })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
            (await SetAsync(kari, article, changeset, new JsonObject { ["social"] = null })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        }
        else
        {
            // The changeset shows no value, so naming the shared draft's needs the permission, as for a field of the entry.
            (await SetAsync(kari, article, changeset, new JsonObject { ["social"] = Social("T2", true) })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        }

        var written = (await SetAsync(kari, article, changeset, new JsonObject { ["social"] = Social("T2") })).Expect(HttpStatusCode.OK).Json;
        var social = (await FieldsAsync(host, article, changeset))["social"]!;
        Assert.Equal(("T2", true), ((string?)social["title"], (bool)social["noIndex"]!));
        // Again changes nothing.
        Assert.True((bool)(await SetAsync(kari, article, changeset, new JsonObject { ["social"] = Social("T2") })).Expect(HttpStatusCode.OK).Json["unchanged"]!);

        // The undo is one the writer can make: the value they can't change stays.
        var undo = (JsonObject)written["undo"]!["input"]!.DeepClone();
        undo.Remove("entry");
        (await kari.PatchJson($"entries/{article}", undo)).Expect(HttpStatusCode.OK);
        social = (await FieldsAsync(host, article, changeset))["social"]!;
        Assert.Equal((where == "fork" ? null : "T", true), ((string?)social["title"], (bool)social["noIndex"]!));

        // Someone who may change it resets it by leaving it out.
        (await SetAsync(host.Authoring, article, changeset, new JsonObject { ["social"] = Social("T3") })).Expect(HttpStatusCode.OK);
        Assert.False((bool)(await FieldsAsync(host, article, changeset))["social"]!["noIndex"]!);
        if (changeset is not null)
        {
            Assert.True((bool)(await FieldsAsync(host, article, null))["social"]!["noIndex"]!);
        }
    }

    [Theory, InlineData("shared"), InlineData("fork"), InlineData("drafted")]
    public async Task One_left_out_of_a_component_is_kept_by_its_key(string where)
    {
        await using var host = await StartAsync();
        using var kari = await ClientAsync(host, Kari);
        var (article, changeset) = await ArticleAsync(host, where);

        (await SetAsync(kari, article, changeset, new JsonObject { ["sections"] = new JsonArray(Hero("a", "A", "Other")) })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await SetAsync(kari, article, changeset, new JsonObject { ["sections"] = new JsonArray(Hero("c", "C", "Gold")) })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");

        // Reordered, with a new one: each keeps its own, nested ones too, and the new one has none.
        (await SetAsync(kari, article, changeset, new JsonObject { ["sections"] = new JsonArray(Faq("Q2"), Hero("c", "C"), Hero("a", "A2")) })).Expect(HttpStatusCode.OK);
        var sections = (await FieldsAsync(host, article, changeset))["sections"]!;
        Assert.Equal("Silver", (string?)sections[0]!["fields"]!["items"]![0]!["fields"]!["badge"]);
        Assert.Equal("Q2", (string?)sections[0]!["fields"]!["items"]![0]!["fields"]!["question"]);
        Assert.Null(sections[1]!["fields"]!["badge"]);
        Assert.Equal(("A2", "Gold"), ((string?)sections[2]!["fields"]!["headline"], (string?)sections[2]!["fields"]!["badge"]));

        // One item written whole, by its path.
        (await SetAsync(kari, article, changeset, new JsonObject { ["sections[k:a]"] = Hero("a", "A3") })).Expect(HttpStatusCode.OK);
        sections = (await FieldsAsync(host, article, changeset))["sections"]!;
        Assert.Equal(("A3", "Gold"), ((string?)sections[2]!["fields"]!["headline"], (string?)sections[2]!["fields"]!["badge"]));
        // Another type of component under the key is another component, and removing one is theirs to do.
        (await SetAsync(kari, article, changeset, new JsonObject { ["sections"] = new JsonArray(Hero("f", "F")) })).Expect(HttpStatusCode.OK);
        Assert.Null((await FieldsAsync(host, article, changeset))["sections"]![0]!["fields"]!["badge"]);
    }

    [Fact]
    public async Task A_component_written_by_its_path_forks_the_shared_drafts_list_and_keeps_its_value()
    {
        await using var host = await StartAsync();
        using var kari = await ClientAsync(host, Kari);
        var (article, changeset) = await ArticleAsync(host, "fork");
        (await SetAsync(kari, article, changeset, new JsonObject { ["sections[k:a]"] = Hero("a", "A2") })).Expect(HttpStatusCode.OK);
        var sections = (await FieldsAsync(host, article, changeset))["sections"]!;
        Assert.Equal(("A2", "Gold"), ((string?)sections[0]!["fields"]!["headline"], (string?)sections[0]!["fields"]!["badge"]));
        Assert.Equal("Silver", (string?)sections[2]!["fields"]!["items"]![0]!["fields"]!["badge"]);
        // Without keys, items are matched by place.
        var other = await Cs.CreateAsync(host);
        var hero = Hero("a", "A3");
        hero.Remove("key");
        (await SetAsync(kari, article, other, new JsonObject { ["sections"] = new JsonArray(hero) })).Expect(HttpStatusCode.OK);
        Assert.Equal("Gold", (string?)(await FieldsAsync(host, article, other))["sections"]![0]!["fields"]!["badge"]);
    }

    [Theory, InlineData("shared"), InlineData("fork"), InlineData("drafted")]
    public async Task One_left_out_of_a_list_of_objects_or_a_rich_text_component_is_kept(string where)
    {
        await using var host = await StartAsync();
        using var kari = await ClientAsync(host, Kari);
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main", extra: new JsonObject
        {
            ["links"] = new JsonArray(Item("a", "label", "A", "Gold"), Item("b", "label", "B")),
            ["content"] = Doc("H", "Silver"),
        }));
        var changeset = await TargetAsync(host, page, where);

        (await SetAsync(kari, page, changeset, new JsonObject { ["content"] = Doc("H", "Other") }, null)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await SetAsync(kari, page, changeset, new JsonObject
        {
            ["links"] = new JsonArray(Item("b", "label", "B"), Item("a", "label", "A2")),
            ["content"] = Doc("H2"),
        }, null)).Expect(HttpStatusCode.OK);
        var fields = await FieldsAsync(host, page, changeset, null);
        Assert.Equal(("A2", "Gold"), ((string?)fields["links"]![1]!["fields"]!["label"], (string?)fields["links"]![1]!["fields"]!["badge"]));
        Assert.Null(fields["links"]![0]!["fields"]!["badge"]);
        var hero = fields["content"]!["content"]![0]!["attrs"]!["fields"]!;
        Assert.Equal(("H2", "Silver"), ((string?)hero["headline"], (string?)hero["badge"]));
    }

    [Theory, InlineData("shared"), InlineData("fork"), InlineData("drafted")]
    public async Task A_part_replaced_whole_and_a_plan_keep_it_too(string where)
    {
        await using var host = await StartAsync();
        using var kari = await ClientAsync(host, Kari);
        var (article, changeset) = await ArticleAsync(host, where);
        (await SetAsync(host.Authoring, article, null, new JsonObject { ["seo.title"] = "Search title" })).Expect(HttpStatusCode.OK);
        if (where == "drafted")
        {
            (await SetAsync(host.Authoring, article, changeset, new JsonObject { ["seo.title"] = "Search title" })).Expect(HttpStatusCode.OK);
        }
        async Task<Reply> PutAsync(JsonObject fields)
        {
            var body = new JsonObject { ["fields"] = fields, ["baseRevision"] = (long)(await Cs.EntryAsync(host, article, changeset, "en"))["sys"]!["revision"]! };
            if (changeset is not null)
            {
                body["changeset"] = changeset;
            }
            return await kari.PutJson($"entries/{article}/parts/en", body);
        }

        var seo = (await FieldsAsync(host, article, changeset))["seo"]!;
        (await PutAsync(new JsonObject { ["heading"] = "Guide 2", ["seo"] = new JsonObject { ["title"] = "Other" } })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        if (where != "fork")
        {
            // A field of the part itself that is left out is set to its default, which is a write of it (a fork shows the defaults).
            (await PutAsync(new JsonObject { ["heading"] = "Guide 2", ["social"] = Social("T2") })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
            (await PutAsync(new JsonObject { ["heading"] = "Guide 2", ["seo"] = seo.DeepClone() })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        }
        (await PutAsync(new JsonObject { ["heading"] = "Guide 2", ["seo"] = seo.DeepClone(), ["social"] = Social("T2") })).Expect(HttpStatusCode.OK);
        var fields = await FieldsAsync(host, article, changeset);
        Assert.Equal("Guide 2", (string?)fields["heading"]);
        Assert.Equal((string?)seo["title"], (string?)fields["seo"]!["title"]);
        Assert.Equal(("T2", true), ((string?)fields["social"]!["title"], (bool)fields["social"]!["noIndex"]!));
        Assert.Empty(fields["sections"]!.AsArray());

        // A plan writes into its changeset: this one, or one of its own.
        var target = changeset ?? await Cs.CreateAsync(host);
        var plan = new JsonObject
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1,
                ["title"] = "Social",
                ["changeset"] = new JsonObject { ["id"] = target, ["title"] = "Social" },
                ["steps"] = new JsonArray(new JsonObject { ["set"] = article, ["locale"] = "en", ["fields"] = new JsonObject { ["social"] = Social("Planned") } }),
            },
        };
        foreach (var outcome in new[] { "updated", "unchanged" })
        {
            var applied = (await kari.PostJson("plans/apply", plan.DeepClone())).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(outcome, (string?)applied["steps"]![0]!["outcome"]);
        }
        var social = (await FieldsAsync(host, article, target))["social"]!;
        Assert.Equal(("Planned", true), ((string?)social["title"], (bool)social["noIndex"]!));
    }

    [Fact]
    public async Task Restoring_a_version_from_before_the_field_existed_keeps_it_and_one_with_another_value_is_refused()
    {
        await using var host = await StartAsync();
        using var kari = await ClientAsync(host, Kari);
        var (article, _) = await ArticleAsync(host, "shared");
        (await SetAsync(host.Authoring, article, null, new JsonObject { ["social"] = Social("Old", false) })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/checkpoints", new JsonObject { ["note"] = "Saved", ["locale"] = "en" })).Expect(HttpStatusCode.Created);
        (await SetAsync(host.Authoring, article, null, new JsonObject { ["social"] = Social("New", true) })).Expect(HttpStatusCode.OK);
        var version = (string)(await host.Authoring.GetJson($"entries/{article}/versions?locale=en")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .First(v => (string?)v!["locale"] == "en")!["id"]!;
        Task<Reply> RestoreAsync(string? changeset) =>
            kari.PostJson($"entries/{article}/versions/{version}/restore", new JsonObject { ["fields"] = new JsonArray("social"), ["changeset"] = changeset });

        (await RestoreAsync(null)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        await Database.ExecuteAsync(host, TestStorage.TestDb.Either(
            "UPDATE aronia.versions SET data = data #- '{social,noIndex}' WHERE id = $1::uuid",
            "UPDATE versions SET data = json_remove(data, '$.social.noIndex') WHERE id = $1"), version);
        foreach (var changeset in new[] { null, await Cs.CreateAsync(host) })
        {
            (await RestoreAsync(changeset)).Expect(HttpStatusCode.OK);
            var social = (await FieldsAsync(host, article, changeset))["social"]!;
            Assert.Equal(("Old", true), ((string?)social["title"], (bool)social["noIndex"]!));
        }
    }

    [Fact]
    public async Task A_part_no_longer_published_keeps_the_shared_drafts_value()
    {
        await using var host = await StartAsync();
        using var kari = await ClientAsync(host, Kari);
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", author, parent: root, extra: new JsonObject { ["social"] = Social("Published", false) }));
        (await host.Authoring.PostJson($"entries/{article}/unpublish")).Expect(HttpStatusCode.OK);
        (await SetAsync(host.Authoring, article, null, new JsonObject { ["social"] = Social("Shared", true) })).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host);
        Assert.Equal("Published", (string?)(await FieldsAsync(host, article, changeset))["social"]!["title"]);

        // What the changeset shows, sent back, changes nothing.
        Assert.True((bool)(await SetAsync(kari, article, changeset, new JsonObject { ["social"] = (await FieldsAsync(host, article, changeset))["social"]!.DeepClone() }))
            .Expect(HttpStatusCode.OK).Json["unchanged"]!);
        (await SetAsync(kari, article, changeset, new JsonObject { ["social"] = Social("Mine") })).Expect(HttpStatusCode.OK);
        var social = (await FieldsAsync(host, article, changeset))["social"]!;
        Assert.Equal(("Mine", true), ((string?)social["title"], (bool)social["noIndex"]!));
    }

    /// <summary>
    /// Whatever the changeset shows (the version last published) and the shared draft has, someone who leaves the protected
    /// values out isn't refused for them, and the fork has the shared draft's: the default where it has none.
    /// </summary>
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_fork_has_the_shared_drafts_value_whatever_the_changeset_shows(bool replace)
    {
        await using var host = await StartAsync();
        using var kari = await ClientAsync(host, Kari);
        var (author, root) = await Entries.DocsRootAsync(host);
        JsonObject? Meta(string state) => state switch { "none" => null, "off" => Social("M", false), _ => Social("M", true) };
        // The protected values in a plain object, a component, a plain object in a component, and a component in one.
        JsonObject Values(string state)
        {
            var hero = Hero("a", "A", state == "on" ? "Gold" : null);
            hero["fields"]!["meta"] = Meta(state);
            var faq = Faq("Q", state == "on" ? "Silver" : null);
            faq["fields"]!["items"]![0]!["fields"]!["answer"] = new JsonObject { ["$markdown"] = "A" };
            return new JsonObject { ["social"] = Meta(state), ["sections"] = state == "none" ? new JsonArray() : new JsonArray(hero, faq) };
        }
        string[] states = ["none", "off", "on"];
        foreach (var (shown, shared) in states.SelectMany(a => states.Select(b => (a, b))))
        {
            var what = $"shown {shown}, shared {shared}";
            var article = await Entries.CreateAndPublishAsync(host, Entries.Article($"guide-{shown}-{shared}", "Guide", author, parent: root, extra: Values(shown)));
            (await host.Authoring.PostJson($"entries/{article}/unpublish")).Expect(HttpStatusCode.OK);
            (await SetAsync(host.Authoring, article, null, Values(shared))).Expect(HttpStatusCode.OK);
            var changeset = await Cs.CreateAsync(host);

            // Neither the badge nor 'meta' or anything in it is sent.
            var set = new JsonObject { ["social"] = Social("Mine"), ["sections"] = new JsonArray(Faq("Mine"), Hero("a", "Mine")) };
            JsonObject written;
            if (replace)
            {
                var view = await Cs.EntryAsync(host, article, changeset, "en");
                set["heading"] = "Guide";
                set["seo"] = view["fields"]!["seo"]!.DeepClone();
                written = (await kari.PutJson($"entries/{article}/parts/en", new JsonObject { ["fields"] = set, ["changeset"] = changeset, ["baseRevision"] = (long)view["sys"]!["revision"]! })).Expect(HttpStatusCode.OK).Json.AsObject();
            }
            else
            {
                written = (await SetAsync(kari, article, changeset, set)).Expect(HttpStatusCode.OK).Json.AsObject();
            }
            await CheckAsync("Mine");

            // The undo changes none of them either.
            var undo = (JsonObject)written["undo"]!["input"]!.DeepClone();
            undo.Remove("entry");
            (await kari.PatchJson($"entries/{article}", undo)).Expect(HttpStatusCode.OK);
            if (shown != "none")
            {
                await CheckAsync(null);
            }

            // One field by its path starts from the shared draft's object.
            if (shared != "none")
            {
                var other = await Cs.CreateAsync(host);
                (await SetAsync(kari, article, other, new JsonObject { ["social.title"] = "Path", ["sections[k:a].headline"] = "Path" })).Expect(HttpStatusCode.OK);
                Assert.Equal(shared == "on", (bool)(await FieldsAsync(host, article, other))["social"]!["noIndex"]!);
            }

            async Task CheckAsync(string? title)
            {
                var fields = await FieldsAsync(host, article, changeset);
                var on = shared == "on";
                Assert.True(on == (bool)fields["social"]!["noIndex"]!, what);
                var hero = fields["sections"]!.AsArray().Single(s => (string?)s!["key"] == "a")!["fields"]!;
                Assert.True((on ? "Gold" : null) == (string?)hero["badge"], what);
                Assert.True(on == ((bool?)hero["meta"]?["noIndex"] ?? false), what);
                var item = fields["sections"]!.AsArray().Single(s => (string?)s!["key"] == "f")!["fields"]!["items"]![0]!["fields"]!;
                Assert.True((on ? "Silver" : null) == (string?)item["badge"], what);
                if (title is not null)
                {
                    Assert.Equal((title, title, title), ((string?)fields["social"]!["title"], (string?)hero["headline"], (string?)item["question"]));
                }
            }
        }
    }

    [Theory, InlineData("shared"), InlineData("fork"), InlineData("drafted")]
    public async Task A_plain_object_left_out_keeps_only_the_protected_value_in_it(string where)
    {
        await using var host = await StartAsync();
        using var kari = await ClientAsync(host, Kari);
        var (article, _) = await ArticleAsync(host, "shared");
        var hero = Hero("a", "A");
        hero["fields"]!["meta"] = Social("M", true);
        (await SetAsync(host.Authoring, article, null, new JsonObject { ["sections"] = new JsonArray(hero) })).Expect(HttpStatusCode.OK);
        var changeset = await TargetAsync(host, article, where);

        (await SetAsync(kari, article, changeset, new JsonObject { ["sections"] = new JsonArray(Hero("a", "A2")) })).Expect(HttpStatusCode.OK);
        var meta = (await FieldsAsync(host, article, changeset))["sections"]![0]!["fields"]!["meta"]!;
        Assert.Equal((null, true), ((string?)meta["title"], (bool)meta["noIndex"]!));
        // Named, it is a write of what is in it.
        hero = Hero("a", "A2");
        hero["fields"]!["meta"] = null;
        (await SetAsync(kari, article, changeset, new JsonObject { ["sections"] = new JsonArray(hero) })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        // Someone who may change it clears it by leaving it out.
        (await SetAsync(host.Authoring, article, changeset, new JsonObject { ["sections"] = new JsonArray(Hero("a", "A3")) })).Expect(HttpStatusCode.OK);
        Assert.Null((await FieldsAsync(host, article, changeset))["sections"]![0]!["fields"]!["meta"]);
    }

    [Fact]
    public async Task Removing_an_item_or_changing_its_type_removes_its_protected_value()
    {
        await using var host = await StartAsync();
        using var kari = await ClientAsync(host, Kari);
        var (article, _) = await ArticleAsync(host, "shared");
        var faq = Faq("Other type");
        faq["key"] = "a";
        var written = (await SetAsync(kari, article, null, new JsonObject { ["sections"] = new JsonArray(faq) })).Expect(HttpStatusCode.OK).Json;
        // Its undo would give the value again, which is a write of it.
        var undo = (JsonObject)written["undo"]!["input"]!.DeepClone();
        undo.Remove("entry");
        (await kari.PatchJson($"entries/{article}", undo)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        // Back to a hero under the key: the value is gone.
        (await SetAsync(kari, article, null, new JsonObject { ["sections"] = new JsonArray(Hero("a", "A")) })).Expect(HttpStatusCode.OK);
        Assert.Null((await FieldsAsync(host, article, null))["sections"]![0]!["fields"]!["badge"]);
    }

    /// <summary>Replacing a part sets a read-only field of the part that is left out to its default too, whoever writes: refused.</summary>
    [Fact]
    public async Task Replacing_a_part_without_a_retired_field_that_has_a_value_is_refused()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAsync(host, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Ada" } });
        await Database.ExecuteAsync(host, TestStorage.TestDb.Either(
            """UPDATE aronia.drafts SET data = jsonb_set(data, '{nickname}', '"Countess"'), changed_fields = ARRAY['name', 'nickname'] WHERE entry_id = $1::uuid AND locale = ''""",
            """UPDATE drafts SET data = json_set(data, '$.nickname', 'Countess'), changed_fields = '["name","nickname"]' WHERE entry_id = $1 AND locale = ''"""), author);
        async Task<Reply> PutAsync(JsonObject fields) => await host.Authoring.PutJson($"entries/{author}/parts/invariant", new JsonObject
        {
            ["fields"] = fields,
            ["baseRevision"] = (long)(await Cs.EntryAsync(host, author))["sys"]!["revision"]!,
        });
        (await PutAsync(new JsonObject { ["name"] = "Ada L" })).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        (await PutAsync(new JsonObject { ["name"] = "Ada L", ["nickname"] = "Countess" })).Expect(HttpStatusCode.OK);
    }

    [Theory, InlineData("shared"), InlineData("fork")]
    public async Task A_permission_from_a_limited_grant_counts_only_where_the_grant_does(string where)
    {
        await using var host = await StartAsync();
        var (inside, _) = await ArticleAsync(host, "shared");
        var root = (string)(await Cs.EntryAsync(host, inside))["sys"]!["parent"]!;
        var author = (string)(await FieldsAsync(host, inside, null))["author"]!["id"]!;
        var outside = await Entries.CreateAsync(host, Entries.Article("outside", "Outside", author, parent: root, extra: new JsonObject { ["social"] = Social("T", true) }));
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = Limited,
            ["grants"] = new JsonArray(new JsonObject { ["role"] = "seoOnly", ["site"] = "docs", ["subtree"] = inside }),
        })).Expect(HttpStatusCode.Created);
        using var client = await ClientAsync(host, Limited);
        foreach (var (entry, kept) in new[] { (inside, false), (outside, true) })
        {
            var changeset = await TargetAsync(host, entry, where);
            var written = (await SetAsync(client, entry, changeset, new JsonObject { ["social"] = Social("T2") })).Expect(HttpStatusCode.OK).Json;
            var social = (await FieldsAsync(host, entry, changeset))["social"]!;
            Assert.Equal(("T2", kept), ((string?)social["title"], (bool)social["noIndex"]!));
            var undo = (JsonObject)written["undo"]!["input"]!.DeepClone();
            undo.Remove("entry");
            (await client.PatchJson($"entries/{entry}", undo)).Expect(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task A_read_only_field_and_a_protected_one_in_the_same_object_are_kept_together()
    {
        await using var host = await StartAsync();
        using var kari = await ClientAsync(host, Kari);
        var (article, changeset) = await ArticleAsync(host, "fork");
        await Database.ExecuteAsync(host, """UPDATE aronia.drafts SET data = jsonb_set(data, '{social,robots}', '"old"') WHERE entry_id = $1::uuid AND locale = 'en'""", article);
        var written = (await SetAsync(kari, article, changeset, new JsonObject { ["social"] = Social("T2") })).Expect(HttpStatusCode.OK).Json;
        var social = (await FieldsAsync(host, article, changeset))["social"]!;
        Assert.Equal(("T2", true, "old"), ((string?)social["title"], (bool)social["noIndex"]!, (string?)social["robots"]));
        var undo = (JsonObject)written["undo"]!["input"]!.DeepClone();
        undo.Remove("entry");
        (await kari.PatchJson($"entries/{article}", undo)).Expect(HttpStatusCode.OK);
        social = (await FieldsAsync(host, article, changeset))["social"]!;
        Assert.Equal((null, true, "old"), ((string?)social["title"], (bool)social["noIndex"]!, (string?)social["robots"]));
    }
}
