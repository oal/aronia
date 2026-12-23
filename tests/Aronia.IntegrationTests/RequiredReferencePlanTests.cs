using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// The published entries a plan lists because a reference becomes required (#339): a reference to an entry that isn't live is refused as
/// a missing value is, so the step says so. Each step's list is compared with what publishing every entry unchanged then answers
/// (<c>requiredRefNotLive</c>, whose errors name every such reference).
/// </summary>
public sealed class RequiredReferencePlanTests(ITestOutputHelper output)
{
    /// <summary>Every place a reference can become required in, as (the field, what has it): each has a key of its own, so a problem's pointer says which.</summary>
    private static readonly (string Field, string Kind, string Holder, string Name)[] Places =
    [
        ("byShared", "ref", "type", "note"), ("byLocale", "ref", "type", "note"), ("byMany", "refs", "type", "note"), ("byAsset", "asset", "type", "note"), ("byLink", "link", "type", "note"),
        ("byObject", "ref", "object", "SeoMeta"), ("byItem", "link", "object", "LinkItem"),
        ("byHero", "ref", "type", "hero"), ("byNested", "refs", "type", "faqItem"), ("byText", "asset", "type", "faq"),
    ];

    /// <summary>The fields of a note that hold the places inside others.</summary>
    private static readonly string[] Holders = ["sections", "blocks", "seo", "links", "content"];

    private static void Require(JsonObject field) => (field["required"], field["nullable"]) = (true, false);

    /// <summary>The model with the places, and the changes of one step of a test.</summary>
    private static void Model(JsonObject m, bool required = false, bool retired = false, bool others = false)
    {
        static JsonArray Fields(JsonObject m, string holder, string name) => holder == "type"
            ? SchemaPlanTests.Type(m, name)["fields"]!.AsArray()
            : m["objects"]!.AsArray().Single(o => (string?)o!["name"] == name)!["fields"]!.AsArray();

        foreach (var (type, key, localized) in new[] { ("article", "seo", false), ("landingPage", "links", false), ("landingPage", "content", true) })
        {
            var holder = EditedModel.Field(m, type, key).DeepClone().AsObject();
            holder.Remove("requiresPermission");
            holder["localized"] = localized;
            Fields(m, "type", "note").Add(holder);
        }
        foreach (var (key, kind, holder, name) in Places)
        {
            var field = new JsonObject
            {
                ["key"] = key, ["kind"] = kind, ["format"] = null, ["required"] = false, ["nullable"] = kind != "refs", ["localized"] = key is "byLocale",
                ["default"] = kind == "refs" ? new JsonArray() : null, ["constraints"] = new JsonObject(), ["builtIn"] = false,
            };
            if (kind != "link")
            {
                field["targets"] = new JsonArray("author", "tag");
            }
            if (required)
            {
                Require(field);
            }
            if (retired && name == "note")
            {
                field["retired"] = true;
            }
            Fields(m, holder, name).Add(field);
        }
        foreach (var holder in retired ? Holders : [])
        {
            EditedModel.Field(m, "note", holder)["retired"] = true;
        }
        // An author is live in every locale of its site while nothing of it is localized.
        EditedModel.Field(m, "author", "bio")["localized"] = others;
        if (others)
        {
            // The same plan gives authors variants and another name, and a site a locale.
            EditedModel.RenameType(m, "author", "person");
            m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!["locales"]!.AsArray().Add("da");
        }
    }

    private static async Task<string> CreateAsync(AroniaTestHost host, string type, string? site, JsonObject fields, string locale = "en") =>
        (string)(await host.Authoring.PostJson("entries", new JsonObject { ["type"] = type, ["site"] = site, ["locale"] = locale, ["fields"] = fields }))
            .Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

    private static async Task PublishAsync(AroniaTestHost host, string entry, params string[] locales) =>
        (await host.Authoring.PostJson($"entries/{entry}/publish", new JsonObject { ["locales"] = new JsonArray([.. locales.Select(l => (JsonNode)l)]), ["invariant"] = true })).Expect(HttpStatusCode.OK);

    /// <summary>Entries to refer to: live in every locale or some, unpublished, deleted, or never published.</summary>
    private static async Task<List<string>> TargetsAsync(AroniaTestHost host)
    {
        var targets = new List<string>();
        foreach (var state in new[] { "live", "live", "draft", "unpublished", "deleted" })
        {
            var author = await CreateAsync(host, "author", null, new JsonObject { ["name"] = $"Author {targets.Count}" });
            if (state != "draft")
            {
                (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
            }
            targets.Add(author);
        }
        foreach (var (site, locales) in new (string?, string[])[] { (null, ["en"]), (null, ["nb"]), (null, ["en", "nb"]), ("docs", ["en"]), ("docs", ["nb"]) })
        {
            var tag = await CreateAsync(host, "tag", site, new JsonObject { ["label"] = "Tag" }, locales[0]);
            foreach (var locale in locales.Skip(1))
            {
                (await host.Authoring.PostJson($"entries/{tag}/locales", new JsonObject { ["locale"] = locale, ["from"] = locales[0] })).Expect(HttpStatusCode.Created);
            }
            await PublishAsync(host, tag, locales);
            targets.Add(tag);
        }
        return targets;
    }

    /// <summary>A note with a reference in every place, each to one of the targets.</summary>
    private static async Task<string> NoteAsync(AroniaTestHost host, string? site, string[] locales, Func<string> target)
    {
        JsonNode Ref() => target();
        JsonObject Link() => new() { ["kind"] = "internal", ["ref"] = target() };
        JsonObject Hero(string key) => new() { ["type"] = "hero", ["key"] = key, ["fields"] = new JsonObject { ["headline"] = "Hero", ["byHero"] = Ref() } };
        JsonObject Text(params JsonNode[] blocks) => new() { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray(blocks) };
        JsonObject Faq(string key) => new()
        {
            ["items"] = new JsonArray(new JsonObject
            {
                ["type"] = "faqItem", ["key"] = key,
                ["fields"] = new JsonObject
                {
                    ["question"] = "Why?", ["byNested"] = new JsonArray(Ref(), Ref()),
                    ["answer"] = Text(new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "So." }) }),
                },
            }),
            ["byText"] = Ref(),
        };
        JsonObject Localized(string locale) => new()
        {
            ["heading"] = "Note " + locale, ["byLocale"] = Ref(), ["blocks"] = new JsonArray(Hero("b")),
            ["content"] = Text(new JsonObject { ["type"] = "component", ["attrs"] = new JsonObject { ["key"] = "c", ["componentType"] = "faq", ["fields"] = Faq("d") } }),
        };
        var fields = Localized(locales[0]);
        (fields["byShared"], fields["byMany"], fields["byAsset"], fields["byLink"]) = (Ref(), new JsonArray(Ref(), Ref()), Ref(), Link());
        fields["sections"] = new JsonArray(Hero("a"), new JsonObject { ["type"] = "faq", ["key"] = "f", ["fields"] = Faq("g") });
        fields["seo"] = new JsonObject { ["byObject"] = Ref() };
        fields["links"] = new JsonArray(new JsonObject { ["key"] = "l", ["fields"] = new JsonObject { ["label"] = "One", ["byItem"] = Link() } });
        var note = await CreateAsync(host, "note", site, fields, locales[0]);
        foreach (var locale in locales.Skip(1))
        {
            (await host.Authoring.PostJson($"entries/{note}/locales", new JsonObject { ["locale"] = locale, ["fields"] = Localized(locale) })).Expect(HttpStatusCode.Created);
        }
        await PublishAsync(host, note, locales);
        return note;
    }

    /// <summary>What a step of the applied plan lists: as many entries as it counts, so none is left out of the sample.</summary>
    private static string[] Affected(JsonArray steps, string kind, string holder, string name, string field)
    {
        var step = Assert.Single(steps, s => (string?)s!["kind"] == kind && (string?)s[holder] == name && (string?)s["field"] == field && s["affectedCount"] is not null)!;
        string[] affected = [.. JsonAssert.Strings(step["affected"]).OfType<string>()];
        Assert.Equal(affected.Length, (int)step["affectedCount"]!);
        return affected;
    }

    private static async Task<JsonArray> AppliedStepsAsync(AroniaTestHost host) =>
        JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT plan::text FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1"))!)!["steps"]!.AsArray();

    /// <summary>What publishing the entries, with none of their references changed, refuses: each one's reason and the pointers of its errors.</summary>
    private static async Task<Dictionary<string, (string Reason, string[] Pointers)>> RefusalsAsync(AroniaTestHost host, IReadOnlyCollection<string> entries)
    {
        var refused = new Dictionary<string, (string Reason, string[] Pointers)>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            (await Cs.PatchAsync(host, entry, null, new JsonObject { ["tagline"] = "Again" })).Expect(HttpStatusCode.OK);
            var answer = await host.Authoring.PostJson($"entries/{entry}/publish?dryRun=true");
            if (answer.Status == HttpStatusCode.OK)
            {
                continue;
            }
            var problem = answer.Expect(HttpStatusCode.UnprocessableEntity).Json;
            Assert.Equal("validation", (string?)problem["code"]);
            refused[entry] = ((string)problem["reason"]!, [.. problem["errors"]!.AsArray().Select(e => (string)e!["pointer"]!)]);
        }
        return refused;
    }

    /// <summary>The pointers publishing the entry, with none of its references changed, refuses with <c>requiredRefNotLive</c>.</summary>
    private static async Task<string[]> RefusedAsync(AroniaTestHost host, string entry, JsonObject? edit = null)
    {
        (await Cs.PatchAsync(host, entry, null, edit ?? new JsonObject { ["tagline"] = "Again" })).Expect(HttpStatusCode.OK);
        var answer = await host.Authoring.PostJson($"entries/{entry}/publish?dryRun=true");
        return answer.Status == HttpStatusCode.OK ? [] :
            [.. answer.Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive")["errors"]!.AsArray().Select(e => (string)e!["pointer"]!)];
    }

    [Theory]
    [InlineData("required", 1)]
    [InlineData("required", 2)]
    [InlineData("requiredWithOthers", 3)]
    [InlineData("requiredWithOthers", 4)]
    [InlineData("writable", 5)]
    [InlineData("writable", 7)]
    public async Task A_plan_lists_the_entries_whose_references_publishing_then_refuses(string change, int seed)
    {
        EditedModel.Use(m => Model(m));
        await using var first = await EditedModel.StartAsync();
        var random = new Random(seed);
        var targets = await TargetsAsync(first);
        var notes = new List<string>();
        foreach (var (site, locales) in new (string?, string[])[] { (null, ["en"]), (null, ["nb"]), (null, ["en", "nb"]), ("docs", ["en"]), ("docs", ["nb"]), ("docs", ["en", "nb"]) })
        {
            // Many live targets, so each place has notes with none dead. A shared note keeps to what every site has.
            string[] live = [targets[0], targets[1], targets[7]];
            string[] usable = site is null ? [.. targets.Take(8)] : [.. targets];
            for (var i = 0; i < 3; i++)
            {
                notes.Add(await NoteAsync(first, site, locales, () => random.Next(2) == 0 ? usable[random.Next(usable.Length)] : live[random.Next(live.Length)]));
            }
        }
        (await first.Authoring.PostConfirmed($"entries/{targets[3]}/unpublish")).Expect(HttpStatusCode.OK);
        (await first.Authoring.PostConfirmed($"entries/{targets[4]}/delete")).Expect(HttpStatusCode.OK);
        AroniaTestHost? second = null;
        if (change == "writable")
        {
            EditedModel.Use(m => Model(m, required: true, retired: true));
            second = await first.RestartAsync();
            // Nothing in a retired field needs a live target (the components' fields are only in retired ones here).
            Assert.Equal(0, (await AppliedStepsAsync(second)).Sum(s => (int?)s!["affectedCount"] ?? 0));
        }
        await using var _ = second;
        EditedModel.Use(m => Model(m, required: true, others: change == "requiredWithOthers"));
        await using var host = await (second ?? first).RestartAsync();
        var steps = await AppliedStepsAsync(host);

        var refused = new Dictionary<string, string[]>();
        foreach (var note in notes)
        {
            refused[note] = await RefusedAsync(host, note);
        }
        string[] Refused(Func<string, bool> where) => [.. refused.Where(r => r.Value.Any(where)).Select(r => r.Key).Order(StringComparer.Ordinal)];

        foreach (var (field, _, holder, name) in Places.Where(p => change != "writable" || p.Name == "note"))
        {
            var expected = Refused(p => p.Split('/').Contains(field));
            Assert.InRange(expected.Length, 1, notes.Count - 1);
            Assert.Equal(expected, Affected(steps, "require", holder, name, field));
            if (change == "writable")
            {
                // As with a missing value, that step beside it says so of the field itself.
                Assert.Empty(Affected(steps, "alterField", holder, name, field));
            }
        }
        foreach (var holder in change == "writable" ? Holders : [])
        {
            var expected = Refused(p => p.StartsWith($"/fields/{holder}/", StringComparison.Ordinal));
            Assert.InRange(expected.Length, 1, notes.Count - 1);
            Assert.Equal(expected, Affected(steps, "alterField", "type", "note", holder));
        }
    }

    /// <summary>
    /// A plan is judged by the model it applies: a new site with a locale no site had makes an entry without variants live there too, where
    /// what it refers to isn't, a shared component among it. An entry is live wherever it refers to itself.
    /// </summary>
    [Fact]
    public async Task The_locales_the_same_plan_adds_count()
    {
        static void Model(JsonObject m, bool after)
        {
            foreach (var (key, source, type) in new[] { ("by", "related", "article"), ("feature", "feature", "article") })
            {
                var field = EditedModel.Field(m, type, source).DeepClone().AsObject();
                (field["key"], field["localized"]) = (key, false);
                if (key == "by")
                {
                    field["targets"] = new JsonArray("author", "tag");
                }
                if (after)
                {
                    Require(field);
                }
                SchemaPlanTests.Type(m, "author")["fields"]!.AsArray().Add(field);
            }
            EditedModel.Field(m, "author", "bio")["localized"] = false;
            if (after)
            {
                m["sites"]!.AsArray().Add(new JsonObject { ["id"] = "danish", ["locales"] = new JsonArray("da"), ["defaultLocale"] = "da", ["urlStrategy"] = "singleLocale" });
            }
        }
        EditedModel.Use(m => Model(m, after: false));
        await using var older = await EditedModel.StartAsync();
        async Task<string> LiveAsync(string type, JsonObject fields)
        {
            var entry = await CreateAsync(older, type, null, fields);
            if (type != "author")
            {
                (await older.Authoring.PostJson($"entries/{entry}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
                await PublishAsync(older, entry, "en", "nb");
            }
            else
            {
                (await older.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
            }
            return entry;
        }
        var tag = await LiveAsync("tag", new() { ["label"] = "Tag" });
        var hero = await LiveAsync("hero", new() { ["headline"] = "Shared" });
        JsonObject Own() => new() { ["type"] = "hero", ["key"] = "a", ["fields"] = new JsonObject { ["headline"] = "Own" } };
        JsonObject Shared() => new() { ["type"] = "hero", ["key"] = "a", ["ref"] = hero };
        var self = await LiveAsync("author", new() { ["name"] = "Self", ["feature"] = Own() });
        (await Cs.PatchAsync(older, self, null, new JsonObject { ["by"] = self })).Expect(HttpStatusCode.OK);
        (await older.Authoring.PostJson($"entries/{self}/publish")).Expect(HttpStatusCode.OK);
        var fine = await LiveAsync("author", new() { ["name"] = "Fine", ["by"] = self, ["feature"] = Own() });
        var tagged = await LiveAsync("author", new() { ["name"] = "Tagged", ["by"] = tag, ["feature"] = Own() });
        var sharing = await LiveAsync("author", new() { ["name"] = "Sharing", ["by"] = self, ["feature"] = Shared() });

        EditedModel.Use(m => Model(m, after: true));
        await using var host = await older.RestartAsync();
        var steps = await AppliedStepsAsync(host);
        Assert.Equal([tagged], Affected(steps, "require", "type", "author", "by"));
        Assert.Equal([sharing], Affected(steps, "require", "type", "author", "feature"));
        foreach (var (entry, expected) in new (string, string[])[] { (self, []), (fine, []), (tagged, ["/fields/by"]), (sharing, ["/fields/feature"]) })
        {
            Assert.Equal(expected, await RefusedAsync(host, entry, new JsonObject { ["handle"] = "again" }));
        }
    }

    /// <summary>A reference to a live entry with fewer readers (<c>referenceRestricted</c>) is listed as one whose target isn't live is.</summary>
    [Fact]
    public async Task A_live_target_with_fewer_readers_is_listed()
    {
        EditedModel.Use(m => By(m, required: false));
        await using var older = await EditedModel.StartAsync();
        var author = await CreateAsync(older, "author", null, new JsonObject { ["name"] = "Author" });
        (await older.Authoring.PostJson($"entries/{author}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        (await older.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        var open = await CreateAsync(older, "author", null, new JsonObject { ["name"] = "Open" });
        (await older.Authoring.PostJson($"entries/{open}/publish")).Expect(HttpStatusCode.OK);
        var restricted = await CreateAsync(older, "note", null, new JsonObject { ["heading"] = "Note", ["by"] = author });
        await PublishAsync(older, restricted, "en");
        var fine = await CreateAsync(older, "note", null, new JsonObject { ["heading"] = "Fine", ["by"] = open });
        await PublishAsync(older, fine, "en");

        EditedModel.Use(m => By(m, required: true));
        await using var host = await older.RestartAsync();
        var affected = Affected(await AppliedStepsAsync(host), "require", "type", "note", "by");
        var refused = await RefusalsAsync(host, [restricted, fine]);
        Assert.Equal([restricted], refused.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("referenceRestricted", refused[restricted].Reason);
        Assert.Equal([restricted], affected.Order(StringComparer.Ordinal));
    }

    /// <summary>A note field that references authors, added to the type.</summary>
    private static void NoteRef(JsonObject m, string key, bool required, params string[] targets) =>
        SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(RefField(key, required, targets));

    private static JsonObject RefField(string key, bool required, params string[] targets)
    {
        var field = new JsonObject
        {
            ["key"] = key, ["kind"] = "ref", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
            ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false, ["targets"] = new JsonArray([.. targets.Select(t => (JsonNode)t)]),
        };
        if (required)
        {
            Require(field);
        }
        return field;
    }

    private static JsonObject RefsField(string key, bool required, params string[] targets)
    {
        var field = new JsonObject
        {
            ["key"] = key, ["kind"] = "refs", ["format"] = null, ["required"] = false, ["nullable"] = false, ["localized"] = false,
            ["default"] = new JsonArray(), ["constraints"] = new JsonObject(), ["builtIn"] = false, ["targets"] = new JsonArray([.. targets.Select(t => (JsonNode)t)]),
        };
        if (required)
        {
            Require(field);
        }
        return field;
    }

    private static async Task<string> CreateNoteAsync(AroniaTestHost host, JsonObject fields, string? site = null)
    {
        var note = await CreateAsync(host, "note", site, fields);
        await PublishAsync(host, note, "en");
        return note;
    }

    /// <summary>A published author with the given own visibility.</summary>
    private static async Task<string> AuthorAsync(AroniaTestHost host, string? visibility = null)
    {
        var author = await CreateAsync(host, "author", null, new JsonObject { ["name"] = $"Author {Guid.NewGuid():N}" });
        if (visibility is not null)
        {
            (await host.Authoring.PostJson($"entries/{author}/visibility", new JsonObject { ["visibility"] = new JsonArray(visibility) })).Expect(HttpStatusCode.OK);
        }
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        return author;
    }

    private static void Same(string[] expected, string[] actual) =>
        Assert.Equal([.. expected.Order(StringComparer.Ordinal)], [.. actual.Order(StringComparer.Ordinal)]);

    [Fact]
    public async Task A_referrer_as_narrow_as_its_target_is_not_listed()
    {
        EditedModel.Use(m => By(m, required: false));
        await using var older = await EditedModel.StartAsync();
        var author = await AuthorAsync(older, "members");
        var note = await CreateAsync(older, "note", null, new JsonObject { ["heading"] = "Note", ["by"] = author });
        (await older.Authoring.PostJson($"entries/{note}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        await PublishAsync(older, note, "en");

        EditedModel.Use(m => By(m, required: true));
        await using var host = await older.RestartAsync();
        var affected = Affected(await AppliedStepsAsync(host), "require", "type", "note", "by");
        var refused = await RefusalsAsync(host, [note]);
        Assert.Empty(refused);
        Assert.Empty(affected);
    }

    [Theory]
    [InlineData("target")]
    [InlineData("referrer")]
    public async Task A_type_minimum_in_the_same_plan_is_judged(string which)
    {
        EditedModel.Use(m => By(m, required: false));
        await using var older = await EditedModel.StartAsync();
        var author = await AuthorAsync(older, which == "referrer" ? "members" : null);
        var note = await CreateNoteAsync(older, new JsonObject { ["heading"] = "Note", ["by"] = author });

        EditedModel.Use(m =>
        {
            By(m, required: true);
            SchemaPlanTests.Type(m, which == "target" ? "author" : "note")["visibility"] = new JsonArray("members");
        });
        await using var host = await older.RestartAsync();
        var affected = Affected(await AppliedStepsAsync(host), "require", "type", "note", "by");
        var refused = await RefusalsAsync(host, [note]);
        if (which == "target")
        {
            Assert.Equal([note], refused.Keys);
            Assert.Equal("referenceRestricted", refused[note].Reason);
        }
        else
        {
            Assert.Empty(refused);
        }
        Same([.. refused.Keys], affected);
    }

    [Fact]
    public async Task A_renamed_group_and_a_type_minimum_in_the_same_plan_are_judged_as_applied()
    {
        EditedModel.Use(m =>
        {
            foreach (var group in m["visibilityGroups"]!.AsArray())
            {
                if ((string?)group!["key"] == "members")
                {
                    group!["key"] = "subscribers";
                    group.AsObject().Remove("renamedFrom");
                }
            }
            By(m, required: false);
        });
        await using var older = await EditedModel.StartAsync();
        var subscriber = await AuthorAsync(older, "subscribers");
        var staff = await AuthorAsync(older, "staff");
        var fine = await CreateNoteAsync(older, new JsonObject { ["heading"] = "Fine", ["by"] = subscriber });
        var restricted = await CreateNoteAsync(older, new JsonObject { ["heading"] = "Restricted", ["by"] = staff });

        EditedModel.Use(m =>
        {
            By(m, required: true);
            SchemaPlanTests.Type(m, "note")["visibility"] = new JsonArray("members");
        });
        await using var host = await older.RestartAsync();
        var affected = Affected(await AppliedStepsAsync(host), "require", "type", "note", "by");
        var refused = await RefusalsAsync(host, [fine, restricted]);
        Assert.Equal([restricted], refused.Keys);
        Assert.Equal("referenceRestricted", refused[restricted].Reason);
        Same([.. refused.Keys], affected);
    }

    [Fact]
    public async Task A_target_page_narrowed_by_a_page_above_it_is_judged_as_applied()
    {
        EditedModel.Use(m => NoteRef(m, "page", required: false, "landingPage"));
        await using var older = await EditedModel.StartAsync();
        var home = await Entries.CreateAsync(older, Entries.LandingPage("home", "Home", site: "main"));
        (await older.Authoring.PostJson($"entries/{home}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        (await older.Authoring.PostJson($"entries/{home}/publish")).Expect(HttpStatusCode.OK);
        var folder = await Entries.CreateAndPublishAsync(older, new JsonObject
        {
            ["type"] = "folderPage", ["site"] = "main", ["parent"] = home,
            ["fields"] = new JsonObject { ["slug"] = "folder", ["heading"] = "Folder" },
        });
        var target = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("target", "Target", site: "main", parent: folder));
        var openHome = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("open", "Open", site: "docs"));
        var openTarget = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("open-target", "Open target", site: "docs", parent: openHome));
        var restricted = await CreateNoteAsync(older, new JsonObject { ["heading"] = "Restricted", ["page"] = target }, site: "main");
        var fine = await CreateNoteAsync(older, new JsonObject { ["heading"] = "Fine", ["page"] = openTarget }, site: "docs");

        EditedModel.Use(m => NoteRef(m, "page", required: true, "landingPage"));
        await using var host = await older.RestartAsync();
        var affected = Affected(await AppliedStepsAsync(host), "require", "type", "note", "page");
        var refused = await RefusalsAsync(host, [restricted, fine]);
        Assert.Equal([restricted], refused.Keys);
        Assert.Equal("referenceRestricted", refused[restricted].Reason);
        Same([.. refused.Keys], affected);
    }

    [Theory]
    [InlineData("minimum")]
    [InlineData("renamed")]
    public async Task A_target_page_narrowed_by_its_type_in_the_same_plan_is_judged_as_applied(string change)
    {
        EditedModel.Use(m => NoteRef(m, "page", required: false, "landingPage"));
        await using var older = await EditedModel.StartAsync();
        var home = await Entries.CreateAsync(older, Entries.LandingPage("home", "Home", site: "main"));
        (await older.Authoring.PostJson($"entries/{home}/publish")).Expect(HttpStatusCode.OK);
        var folder = await Entries.CreateAndPublishAsync(older, new JsonObject
        {
            ["type"] = "folderPage", ["site"] = "main", ["parent"] = home,
            ["fields"] = new JsonObject { ["slug"] = "folder", ["heading"] = "Folder" },
        });
        var target = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("target", "Target", site: "main", parent: folder));
        var openHome = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("open", "Open", site: "docs"));
        var openTarget = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("open-target", "Open target", site: "docs", parent: openHome));
        var restricted = await CreateNoteAsync(older, new JsonObject { ["heading"] = "Restricted", ["page"] = target }, site: "main");
        var fine = await CreateNoteAsync(older, new JsonObject { ["heading"] = "Fine", ["page"] = openTarget }, site: "docs");

        EditedModel.Use(m =>
        {
            NoteRef(m, "page", required: true, "landingPage");
            if (change == "renamed")
            {
                EditedModel.RenameType(m, "folderPage", "sectionPage");
                SchemaPlanTests.Type(m, "sectionPage")["visibility"] = new JsonArray("members");
            }
            else
            {
                SchemaPlanTests.Type(m, "folderPage")["visibility"] = new JsonArray("members");
            }
        });
        await using var host = await older.RestartAsync();
        var affected = Affected(await AppliedStepsAsync(host), "require", "type", "note", "page");
        var refused = await RefusalsAsync(host, [restricted, fine]);
        Assert.Equal([restricted], refused.Keys);
        Assert.Equal("referenceRestricted", refused[restricted].Reason);
        Same([.. refused.Keys], affected);
    }

    [Fact]
    public async Task A_reference_inside_a_component_is_judged_as_applied()
    {
        EditedModel.Use(m => SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(RefField("byHero", required: false, "author")));
        await using var older = await EditedModel.StartAsync();
        var member = await AuthorAsync(older, "members");
        var open = await AuthorAsync(older);
        JsonObject Hero(string key, string author) => new()
        {
            ["type"] = "hero", ["key"] = key,
            ["fields"] = new JsonObject { ["headline"] = "Hero", ["byHero"] = author },
        };
        var restricted = await CreateNoteAsync(older, new JsonObject { ["heading"] = "Restricted", ["sections"] = new JsonArray(Hero("a", member)) });
        var fine = await CreateNoteAsync(older, new JsonObject { ["heading"] = "Fine", ["sections"] = new JsonArray(Hero("a", open)) });

        EditedModel.Use(m => SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(RefField("byHero", required: true, "author")));
        await using var host = await older.RestartAsync();
        var affected = Affected(await AppliedStepsAsync(host), "require", "type", "hero", "byHero");
        var refused = await RefusalsAsync(host, [restricted, fine]);
        Assert.Equal([restricted], refused.Keys);
        Assert.Equal("referenceRestricted", refused[restricted].Reason);
        Same([.. refused.Keys], affected);
    }

    [Fact]
    public async Task A_reference_inside_a_plain_object_is_judged_as_applied()
    {
        static void Model(JsonObject m, bool required)
        {
            var seo = EditedModel.Field(m, "article", "seo").DeepClone().AsObject();
            seo.Remove("requiresPermission");
            seo["localized"] = false;
            SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(seo);
            m["objects"]!.AsArray().Single(o => (string?)o!["name"] == "SeoMeta")!["fields"]!.AsArray().Add(RefField("byObject", required, "author"));
        }
        EditedModel.Use(m => Model(m, required: false));
        await using var older = await EditedModel.StartAsync();
        var member = await AuthorAsync(older, "members");
        var open = await AuthorAsync(older);
        var restricted = await CreateNoteAsync(older, new JsonObject { ["heading"] = "Restricted", ["seo"] = new JsonObject { ["byObject"] = member } });
        var fine = await CreateNoteAsync(older, new JsonObject { ["heading"] = "Fine", ["seo"] = new JsonObject { ["byObject"] = open } });

        EditedModel.Use(m => Model(m, required: true));
        await using var host = await older.RestartAsync();
        var affected = Affected(await AppliedStepsAsync(host), "require", "object", "SeoMeta", "byObject");
        var refused = await RefusalsAsync(host, [restricted, fine]);
        Assert.Equal([restricted], refused.Keys);
        Assert.Equal("referenceRestricted", refused[restricted].Reason);
        Same([.. refused.Keys], affected);
    }

    [Fact]
    public async Task A_shared_component_to_an_entry_with_fewer_readers_is_judged_as_applied()
    {
        static void Model(JsonObject m, bool required)
        {
            SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(new JsonObject
            {
                ["key"] = "feature", ["kind"] = "component", ["format"] = null, ["required"] = required, ["nullable"] = !required, ["localized"] = false,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false, ["components"] = new JsonArray("hero"),
            });
        }
        EditedModel.Use(m => Model(m, required: false));
        await using var older = await EditedModel.StartAsync();
        var hero = await CreateAsync(older, "hero", null, new JsonObject { ["headline"] = "Shared" });
        await PublishAsync(older, hero, "en");
        var note = await CreateNoteAsync(older, new JsonObject
        {
            ["heading"] = "Note", ["feature"] = new JsonObject { ["type"] = "hero", ["key"] = "a", ["ref"] = hero },
        });

        EditedModel.Use(m =>
        {
            Model(m, required: true);
            SchemaPlanTests.Type(m, "hero")["visibility"] = new JsonArray("members");
        });
        await using var host = await older.RestartAsync();
        var affected = Affected(await AppliedStepsAsync(host), "require", "type", "note", "feature");
        var refused = await RefusalsAsync(host, [note]);
        Assert.Equal([note], refused.Keys);
        Assert.Equal("referenceRestricted", refused[note].Reason);
        Same([.. refused.Keys], affected);
    }

    [Fact]
    public async Task A_reference_in_a_retired_field_made_writable_again_is_judged_as_applied()
    {
        static void Model(JsonObject m, bool required, bool? retired)
        {
            SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(RefField("byHero", required, "author"));
            var sections = EditedModel.Field(m, "note", "sections");
            if (retired == true)
            {
                sections["retired"] = true;
            }
            else if (retired == false)
            {
                sections.Remove("retired");
            }
        }
        EditedModel.Use(m => Model(m, required: false, retired: null));
        await using var first = await EditedModel.StartAsync();
        var member = await AuthorAsync(first, "members");
        var open = await AuthorAsync(first);
        JsonObject Hero(string key, string author) => new()
        {
            ["type"] = "hero", ["key"] = key,
            ["fields"] = new JsonObject { ["headline"] = "Hero", ["byHero"] = author },
        };
        var restricted = await CreateNoteAsync(first, new JsonObject { ["heading"] = "Restricted", ["sections"] = new JsonArray(Hero("a", member)) });
        var fine = await CreateNoteAsync(first, new JsonObject { ["heading"] = "Fine", ["sections"] = new JsonArray(Hero("a", open)) });

        EditedModel.Use(m => Model(m, required: true, retired: true));
        var second = await first.RestartAsync();
        await using var _ = second;
        EditedModel.Use(m => Model(m, required: true, retired: false));
        await using var host = await second.RestartAsync();
        var affected = Affected(await AppliedStepsAsync(host), "alterField", "type", "note", "sections");
        var refused = await RefusalsAsync(host, [restricted, fine]);
        Assert.Equal([restricted], refused.Keys);
        Assert.Equal("referenceRestricted", refused[restricted].Reason);
        Same([.. refused.Keys], affected);
    }

    [Fact]
    public async Task An_entry_refused_for_both_reasons_is_counted_once()
    {
        EditedModel.Use(m => SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(RefsField("byMany", required: false, "author")));
        await using var first = await EditedModel.StartAsync();
        var author = await AuthorAsync(first, "members");
        var note = await CreateNoteAsync(first, new JsonObject { ["heading"] = "Note", ["byMany"] = new JsonArray(author) });
        (await first.Authoring.PostConfirmed($"entries/{author}/unpublish")).Expect(HttpStatusCode.OK);

        EditedModel.Use(m => SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(RefsField("byMany", required: true, "author")));
        await using var host = await first.RestartAsync();
        var steps = await AppliedStepsAsync(host);
        var affected = Affected(steps, "require", "type", "note", "byMany");
        Assert.Equal([note], affected);
        var refused = await RefusalsAsync(host, [note]);
        Assert.Equal("requiredRefNotLive", refused[note].Reason);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{note}/publish?dryRun=true")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenceRestricted");
    }

    [Fact]
    public async Task Planning_reads_nothing_per_entry()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; what is read is decided in the core, for both storages.");
        await using var host = await PendingAsync();
        await SeedAsync(host, 1);
        var plain = await DerivedDraftRouteTests.RoundTripsAsync(host, () => PlannedAsync(host, 0));
        await SeedAsync(host, 300, dead: 3);
        Assert.Equal(plain, await DerivedDraftRouteTests.RoundTripsAsync(host, () => PlannedAsync(host, 100)));
    }

    /// <summary>
    /// A plan that makes a reference of <c>ARONIA_PERF_ENTRIES</c> (default 100 000) published entries required, each to an entry of its own, one in
    /// a hundred of which isn't live. Runs only with <c>ARONIA_PERF=1</c>, on the storage chosen.
    /// </summary>
    [Fact]
    public async Task A_plan_over_many_references()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to measure a schema plan over many entries.");
        var count = int.Parse(Environment.GetEnvironmentVariable("ARONIA_PERF_ENTRIES") ?? "100000", CultureInfo.InvariantCulture);
        await using var host = await PendingAsync();
        await SeedAsync(host, count, dead: 100);
        for (var run = 0; run < 5; run++)
        {
            var started = Stopwatch.GetTimestamp();
            await PlannedAsync(host, count / 100);
            output.WriteLine($"{(SqliteTestStorage.Selected ? "SQLite" : "Postgres")}, {count:N0} entries: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
        }
        if (!SqliteTestStorage.Selected)
        {
            output.WriteLine($"{await DerivedDraftRouteTests.RoundTripsAsync(host, () => PlannedAsync(host, count / 100))} round trips");
        }
    }

    /// <summary>A note's invariant reference to an author.</summary>
    private static void By(JsonObject m, bool required)
    {
        var by = EditedModel.Field(m, "article", "related").DeepClone().AsObject();
        (by["key"], by["localized"], by["targets"]) = ("by", false, new JsonArray("author"));
        if (required)
        {
            Require(by);
        }
        SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(by);
    }

    /// <summary>A host whose database has the model without the required reference applied, so <c>schema.plan</c> makes it required.</summary>
    private static async Task<AroniaTestHost> PendingAsync()
    {
        EditedModel.Use(m => By(m, required: false));
        var (older, hash) = (EditedModel.Model.ManifestJson, (string)JsonNode.Parse(EditedModel.Model.ManifestJson)!["hash"]!);
        EditedModel.Use(m => By(m, required: true));
        var host = await EditedModel.StartAsync();
        await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = $1, manifest = $2::jsonb", hash, older);
        return host;
    }

    private static async Task PlannedAsync(AroniaTestHost host, int affected)
    {
        var steps = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!["steps"]!.AsArray();
        Assert.Equal(affected, (int)steps.Single(s => (string?)s!["kind"] == "require")!["affectedCount"]!);
    }

    /// <summary>Published notes straight into the tables, each with a published author of its own, but for one in <paramref name="dead"/>, whose author isn't.</summary>
    private static async Task SeedAsync(AroniaTestHost host, int count, int dead = int.MaxValue)
    {
        var author = await CreateAsync(host, "author", null, new JsonObject { ["name"] = $"Template {count}" });
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        var note = await CreateAsync(host, "note", null, new JsonObject { ["heading"] = "Template", ["by"] = author });
        await PublishAsync(host, note, "en");

        await using var connection = await TestDb.OpenAsync(host);
        var q = connection.IsSqlite ? "" : "aronia.";
        async Task RunAsync(string sql)
        {
            await using var command = connection.Command(connection.Of(sql, sql));
            command.CommandTimeout = 600;
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        async Task CopyAsync(string table, string key, string from, params (string Column, string Value)[] values)
        {
            string columns;
            await using (var command = connection.Command(connection.Of($"SELECT * FROM {q}{table} LIMIT 0", $"SELECT * FROM {table} LIMIT 0")))
            await using (var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken))
            {
                columns = string.Join(", ", Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
            }
            var selected = columns.Split(", ").Select(c => values.FirstOrDefault(v => v.Column == c).Value ?? "t." + c);
            await RunAsync($"INSERT INTO {q}{table} ({columns}) SELECT {string.Join(", ", selected)} FROM {q}{table} t CROSS JOIN seed s WHERE t.{key} = '{from}'");
        }
        var numbers = connection.IsSqlite ? $"(WITH RECURSIVE g (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM g WHERE n < {count}) SELECT n FROM g) AS s" : $"generate_series(1, {count}) AS s(n)";
        await RunAsync($"CREATE TEMP TABLE seed AS SELECT s.n AS n, uuidv7() AS author, uuidv7() AS note, uuidv7() AS av, uuidv7() AS nv, uuidv7() AS vv, uuidv7() AS bv FROM {numbers}");
        await CopyAsync("entries", "id", author, ("id", "s.author"));
        await CopyAsync("entries", "id", note, ("id", "s.note"));
        // Parts, their versions, then the parts naming what is published: each refers to the other.
        await CopyAsync("parts", "entry_id", author, ("entry_id", "s.author"), ("published_version_id", "NULL"));
        await CopyAsync("parts", "entry_id", note, ("entry_id", "s.note"), ("published_version_id", "NULL"));
        await CopyAsync("versions", "entry_id", author, ("entry_id", "s.author"), ("id", "CASE WHEN t.locale = '' THEN s.av ELSE s.bv END"));
        var data = connection.IsSqlite ? $"replace(t.data, '{author}', s.author)" : $"replace(t.data::text, '{author}', s.author::text)::jsonb";
        await CopyAsync("versions", "entry_id", note, ("entry_id", "s.note"), ("id", "CASE WHEN t.locale = '' THEN s.nv ELSE s.vv END"), ("data", data));
        await RunAsync($"UPDATE {q}parts SET published_version_id = CASE WHEN locale = '' THEN s.av ELSE s.bv END FROM seed s WHERE entry_id = s.author AND s.n % {dead} <> 0");
        await RunAsync($"UPDATE {q}parts SET published_version_id = CASE WHEN locale = '' THEN s.nv ELSE s.vv END FROM seed s WHERE entry_id = s.note");
        await RunAsync("DROP TABLE seed");
        await RunAsync(connection.IsSqlite ? "ANALYZE" : "ANALYZE aronia.entries; ANALYZE aronia.parts; ANALYZE aronia.versions");
    }
}
