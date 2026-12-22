using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations.Changesets;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Rules tightened on a retired field, or on a field inside one (#326): nobody can change the value, so it neither holds back the rest
/// of its entry nor is listed by a plan, a missing required one included. The step that makes the field writable again lists what
/// publishing then refuses. (Which types, nodes and targets a field allows: <see cref="DisallowedValuesTests"/>.)
/// </summary>
public sealed class RetiredFieldRulesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Link() => new() { ["kind"] = "external", ["href"] = "https://example.com" };

    private static JsonObject Hero(string key, string headline, JsonObject? link = null) => new()
    {
        ["type"] = "hero", ["key"] = key, ["fields"] = new JsonObject { ["headline"] = headline, ["callToAction"] = link },
    };

    private static JsonObject EmptyFaq(string key) => new() { ["type"] = "faq", ["key"] = key, ["fields"] = new JsonObject { ["items"] = new JsonArray() } };

    private static Task<string> NoteAsync(AroniaTestHost host, string heading, JsonObject extra)
    {
        var fields = new JsonObject { ["heading"] = heading };
        foreach (var (key, value) in extra)
        {
            fields[key] = value?.DeepClone();
        }
        return Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = fields });
    }

    private static void Required(JsonObject field)
    {
        field["required"] = true;
        field["nullable"] = false;
    }

    /// <summary>Fewer items, a shorter text, a pattern, and required values: in note.sections and the components in it.</summary>
    private static void Tightened(JsonObject m)
    {
        EditedModel.Field(m, "note", "sections")["constraints"] = new JsonObject { ["maxItems"] = 1 };
        EditedModel.Field(m, "hero", "headline")["constraints"] = new JsonObject { ["maxLength"] = 10, ["pattern"] = "^[a-z]+$" };
        Required(EditedModel.Field(m, "hero", "callToAction"));
        Required(EditedModel.Field(m, "faq", "items"));
    }

    private static void Retire(JsonObject m) => EditedModel.Field(m, "note", "sections")["retired"] = true;

    private static async Task<JsonArray> AppliedStepsAsync(AroniaTestHost host) =>
        JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT plan::text FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1"))!)!["steps"]!.AsArray();

    /// <summary>The entries the steps of one kind about a field list, which are as many as they count.</summary>
    private static string[] Affected(JsonArray steps, string kind, string name, string field, string holder = "type")
    {
        var step = Assert.Single(steps, s => (string?)s!["kind"] == kind && (string?)s[holder] == name && (string?)s["field"] == field)!;
        string[] affected = [.. JsonAssert.Strings(step["affected"]).OfType<string>()];
        Assert.Equal(affected.Length, (int)step["affectedCount"]!);
        return affected;
    }

    private static string[] Sorted(params string[] ids) => [.. ids.Order(StringComparer.Ordinal)];

    /// <summary>Changes another field of the invariant part, which warns of nothing, and publishes it.</summary>
    private static async Task PublishesAsync(AroniaTestHost host, string entry, JsonObject edit)
    {
        var written = (await Cs.PatchAsync(host, entry, null, edit)).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] is "fieldInvalid" or "requiredMissing");
        (await host.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
    }

    /// <summary>Changes another field, which warns of the problems at these paths, and publishing refuses exactly them.</summary>
    private static async Task RefusedAsync(AroniaTestHost host, string entry, JsonObject edit, params (string Path, string Code)[] expected)
    {
        var written = (await Cs.PatchAsync(host, entry, null, edit)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(expected, written["warnings"]!.AsArray().Select(w => ((string)w!["path"]!, (string)w["code"]!)).Where(w => w.Item2 is "fieldInvalid" or "requiredMissing"));
        var reason = expected.Any(e => e.Code == "requiredMissing") ? "requiredMissing" : "fieldInvalid";
        var refused = (await host.Authoring.PostJson($"entries/{entry}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", reason);
        Assert.Equal(expected, refused["errors"]!.AsArray().Select(e => ((string)e!["pointer"]!, (string)e["code"]!)));
    }

    [Fact]
    public async Task Rules_tightened_in_a_retired_field_hold_nothing_back_until_it_is_writable_again()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var values = await NoteAsync(older, "Values", new() { ["sections"] = new JsonArray(Hero("a", "Ride Along With Us")) });
        var items = await NoteAsync(older, "Items", new() { ["sections"] = new JsonArray(Hero("a", "ride", Link()), Hero("b", "along", Link())) });
        var missing = await NoteAsync(older, "Missing", new() { ["sections"] = new JsonArray(EmptyFaq("a")) });
        var fine = await NoteAsync(older, "Fine", new() { ["sections"] = new JsonArray(Hero("a", "ride", Link())) });
        // The same components in a field that is still written.
        var written = await NoteAsync(older, "Written", new() { ["blocks"] = new JsonArray(Hero("a", "Ride Along With Us"), EmptyFaq("b")) });

        EditedModel.Use(Retire);
        await using var retired = await older.RestartAsync();
        var scheduled = await Cs.CreateAsync(retired, "Scheduled");
        (await Cs.PatchAsync(retired, items, scheduled, new JsonObject { ["tagline"] = "Scheduled" })).Expect(HttpStatusCode.OK);
        (await retired.Authoring.PostJson($"changesets/{scheduled}/schedule", new JsonObject { ["publishAt"] = retired.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);

        EditedModel.Use(m =>
        {
            Tightened(m);
            Retire(m);
        });
        await using var tightened = await retired.RestartAsync();
        var steps = await AppliedStepsAsync(tightened);
        Assert.Empty(Affected(steps, "alterField", "note", "sections"));
        Assert.Equal([written], Affected(steps, "alterField", "hero", "headline"));
        Assert.Equal([written], Affected(steps, "require", "hero", "callToAction"));
        Assert.Equal([written], Affected(steps, "require", "faq", "items"));

        foreach (var entry in new[] { values, missing, fine })
        {
            await PublishesAsync(tightened, entry, new() { ["tagline"] = "Again" });
        }
        await RefusedAsync(tightened, written, new() { ["heading"] = "Again" },
            ("/fields/blocks/0/fields/headline", "fieldInvalid"), ("/fields/blocks/0/fields/headline", "fieldInvalid"),
            ("/fields/blocks/0/fields/callToAction", "requiredMissing"), ("/fields/blocks/1/fields/items", "requiredMissing"));
        // The scheduled changeset publishes when it comes due, and what is stored is served as it was.
        tightened.Clock.Advance(TimeSpan.FromHours(2));
        await tightened.Services.GetRequiredService<ScheduledPublisher>().RunDueAsync(Ct);
        Assert.Equal("published", (string?)(await Cs.GetAsync(tightened, scheduled))["state"]);
        var served = (await tightened.Query.GetJson($"entries/{items}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal(("Scheduled", 2), ((string?)served["tagline"], served["sections"]!.AsArray().Count));
        served = (await tightened.Query.GetJson($"entries/{values}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Ride Along With Us", (string?)served["sections"]![0]!["fields"]!["headline"]);

        EditedModel.Use(Tightened);
        await using var host = await tightened.RestartAsync();
        // Missing values deeper inside too: no other step of this plan says so.
        Assert.Equal(Sorted(values, items, missing), Affected(await AppliedStepsAsync(host), "alterField", "note", "sections"));
        await PublishesAsync(host, fine, new() { ["tagline"] = "Writable" });
        await RefusedAsync(host, values, new() { ["tagline"] = "Writable" },
            ("/fields/sections/0/fields/headline", "fieldInvalid"), ("/fields/sections/0/fields/headline", "fieldInvalid"), ("/fields/sections/0/fields/callToAction", "requiredMissing"));
        await RefusedAsync(host, items, new() { ["tagline"] = "Writable" }, ("/fields/sections", "fieldInvalid"));
        await RefusedAsync(host, missing, new() { ["tagline"] = "Writable" }, ("/fields/sections/0/fields/items", "requiredMissing"));
        // An editor can mend all of it now.
        foreach (var entry in new[] { values, items, missing })
        {
            await PublishesAsync(host, entry, new() { ["sections"] = new JsonArray(Hero("n", "ride", Link())) });
        }
    }

    /// <summary>Every kind of rule on an entry's own retired fields, an empty one made required among them.</summary>
    [Fact]
    public async Task Rules_tightened_on_an_entrys_own_retired_fields_hold_nothing_back()
    {
        static JsonObject Field(string key, string kind, JsonNode? item = null)
        {
            var field = new JsonObject
            {
                ["key"] = key, ["kind"] = kind, ["format"] = kind == "number" ? "float64" : null, ["required"] = false, ["nullable"] = kind != "list", ["localized"] = false,
                ["default"] = kind == "list" ? new JsonArray() : null, ["constraints"] = new JsonObject(), ["builtIn"] = false,
            };
            if (item is not null)
            {
                field["item"] = item;
            }
            return field;
        }
        static void Fields(JsonObject m, Action<string, JsonObject> each)
        {
            foreach (var field in new[] { Field("code", "text"), Field("part", "slug"), Field("rank", "number"), Field("must", "text"), Field("words", "list", new JsonObject { ["kind"] = "text", ["format"] = null }) })
            {
                each((string)field["key"]!, field);
                SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(field);
            }
        }
        static void Narrow(string key, JsonObject field)
        {
            if (key == "must")
            {
                Required(field);
                return;
            }
            field["constraints"] = key switch
            {
                "code" => new JsonObject { ["pattern"] = "^[0-9]+$" },
                "part" => new JsonObject { ["maxLength"] = 3 },
                "rank" => new JsonObject { ["max"] = 5 },
                _ => new JsonObject { ["maxItems"] = 1 },
            };
        }
        EditedModel.Use(m => Fields(m, (_, _) => { }));
        await using var older = await EditedModel.StartAsync();
        var note = await NoteAsync(older, "Own", new() { ["code"] = "abc", ["part"] = "long-part", ["rank"] = 9, ["words"] = new JsonArray("one", "two") });

        EditedModel.Use(m => Fields(m, (key, field) =>
        {
            Narrow(key, field);
            field["retired"] = true;
        }));
        // Retired and tightened by one plan.
        await using var tightened = await older.RestartAsync();
        Assert.Equal(0, (await AppliedStepsAsync(tightened)).Sum(s => (int?)s!["affectedCount"] ?? 0));
        await PublishesAsync(tightened, note, new() { ["tagline"] = "Again" });

        EditedModel.Use(m => Fields(m, Narrow));
        await using var host = await tightened.RestartAsync();
        var steps = await AppliedStepsAsync(host);
        foreach (var key in new[] { "code", "part", "rank", "words" })
        {
            Assert.Equal([note], Affected(steps, "alterField", "note", key));
        }
        // An empty value of the step's own field is what its require step is about.
        Assert.Equal([note], Affected(steps, "require", "note", "must"));
        await RefusedAsync(host, note, new() { ["tagline"] = "Writable" }, ("/fields/code", "fieldInvalid"), ("/fields/part", "fieldInvalid"),
            ("/fields/rank", "fieldInvalid"), ("/fields/must", "requiredMissing"), ("/fields/words", "fieldInvalid"));
    }

    [Fact]
    public async Task Entries_sharing_a_retired_unique_value_publish_and_are_listed_once_it_is_writable()
    {
        static void Unique(JsonObject m) => EditedModel.Field(m, "note", "tagline")["constraints"] = new JsonObject { ["unique"] = true };
        static void Retired(JsonObject m) => EditedModel.Field(m, "note", "tagline")["retired"] = true;
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var one = await NoteAsync(older, "One", new() { ["tagline"] = "Shared" });
        var two = await NoteAsync(older, "Two", new() { ["tagline"] = "Shared" });
        var own = await NoteAsync(older, "Own", new() { ["tagline"] = "Its own" });
        EditedModel.Use(Retired);
        await using var second = await older.RestartAsync();
        EditedModel.Use(m =>
        {
            Unique(m);
            Retired(m);
        });
        await using var third = await second.RestartAsync();
        Assert.Empty(Affected(await AppliedStepsAsync(third), "alterField", "note", "tagline"));
        await PublishesAsync(third, one, new() { ["heading"] = "Again" });

        EditedModel.Use(Unique);
        await using var host = await third.RestartAsync();
        Assert.Equal(Sorted(one, two), Affected(await AppliedStepsAsync(host), "alterField", "note", "tagline"));
        foreach (var entry in new[] { one, own })
        {
            (await Cs.PatchAsync(host, entry, null, new JsonObject { ["heading"] = "Writable" })).Expect(HttpStatusCode.OK);
        }
        (await host.Authoring.PostJson($"entries/{own}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{one}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "notUnique");
        await PublishesAsync(host, one, new() { ["tagline"] = "Another" });
    }

    /// <summary>
    /// The step that makes a field writable lists missing values at any depth: in a plain object's field and in one inside itself, but
    /// none under a field that stays retired. When the plan also makes the inner field required, that step lists them as well.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_field_made_writable_again_lists_the_missing_values_deeper_inside_it(bool requiredBefore)
    {
        static JsonArray SeoMeta(JsonObject m) => m["objects"]!.AsArray().Single(o => (string?)o!["name"] == "SeoMeta")!["fields"]!.AsArray();
        static void Before(JsonObject m)
        {
            var cards = EditedModel.Field(m, "article", "sections").DeepClone().AsObject();
            cards["key"] = "cards";
            SeoMeta(m).Add(cards);
        }
        // note.blocks stays retired throughout.
        static void Blocks(JsonObject m) => EditedModel.Field(m, "note", "blocks")["retired"] = true;
        static void Retired(JsonObject m)
        {
            Before(m);
            Blocks(m);
            Retire(m);
            EditedModel.Field(m, "menuItem", "items")["retired"] = true;
            SeoMeta(m).Single(f => (string?)f!["key"] == "cards")!["retired"] = true;
        }
        static void Require(JsonObject m)
        {
            Required(EditedModel.Field(m, "hero", "callToAction"));
            Required(EditedModel.Field(m, "menuItem", "link"));
        }
        static JsonObject Item(string key, JsonObject? link, params JsonObject[] items) => new()
        {
            ["type"] = "menuItem", ["key"] = key, ["fields"] = new JsonObject { ["label"] = key, ["link"] = link, ["items"] = new JsonArray([.. items]) },
        };

        EditedModel.Use(Before);
        await using var older = await EditedModel.StartAsync();
        var (author, docs) = await Entries.DocsRootAsync(older);
        var note = await NoteAsync(older, "Note", new() { ["sections"] = new JsonArray(Hero("a", "One"), Hero("b", "Two")) });
        var still = await NoteAsync(older, "Still retired", new() { ["blocks"] = new JsonArray(Hero("a", "One")) });
        var article = await Entries.CreateAndPublishAsync(older, Entries.Article("object", "Object", author, docs, extra: new() { ["seo"] = new JsonObject { ["cards"] = new JsonArray(Hero("a", "One")) } }));
        var menu = await Entries.CreateAndPublishAsync(older, new JsonObject
        {
            ["type"] = "menu", ["site"] = "main", ["locale"] = "en",
            ["fields"] = new JsonObject { ["key"] = "main", ["items"] = new JsonArray(Item("a", Link(), Item("b", Link(), Item("c", null)))) },
        });
        EditedModel.Use(Retired);
        await using var retired = await older.RestartAsync();
        if (requiredBefore)
        {
            EditedModel.Use(m =>
            {
                Retired(m);
                Require(m);
            });
        }
        await using var second = await retired.RestartAsync();
        if (requiredBefore)
        {
            var required = await AppliedStepsAsync(second);
            Assert.Empty(Affected(required, "require", "hero", "callToAction"));
            Assert.Empty(Affected(required, "require", "menuItem", "link"));
            await PublishesAsync(second, article, new() { ["heading"] = "Again" });
        }
        EditedModel.Use(m =>
        {
            Before(m);
            Blocks(m);
            Require(m);
        });
        await using var host = await second.RestartAsync();
        var steps = await AppliedStepsAsync(host);
        Assert.Equal([note], Affected(steps, "alterField", "note", "sections"));
        Assert.Equal([article], Affected(steps, "alterField", "SeoMeta", "cards", "object"));
        Assert.Equal([menu], Affected(steps, "alterField", "menuItem", "items"));
        if (!requiredBefore)
        {
            Assert.Equal(Sorted(note, article), Affected(steps, "require", "hero", "callToAction"));
            Assert.Equal([menu], Affected(steps, "require", "menuItem", "link"));
        }
        await RefusedAsync(host, article, new() { ["heading"] = "Writable" }, ("/fields/seo/cards/0/fields/callToAction", "requiredMissing"));
        await PublishesAsync(host, still, new() { ["heading"] = "Writable" });
    }

    /// <summary>hero.by, a reference to an author.</summary>
    private static void Referring(JsonObject m)
    {
        var by = EditedModel.Field(m, "article", "related").DeepClone().AsObject();
        by["key"] = "by";
        by["targets"] = new JsonArray("author");
        SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(by);
    }

    /// <summary>hero.by, required.</summary>
    private static void Demanding(JsonObject m)
    {
        Referring(m);
        Required(EditedModel.Field(m, "hero", "by"));
    }

    /// <summary>A required reference inside a retired field can't be pointed elsewhere, so it neither holds back its entry nor keeps its target live, as the field's own.</summary>
    [Fact]
    public async Task A_required_reference_inside_a_retired_field_needs_no_live_target()
    {
        EditedModel.Use(Referring);
        await using var older = await EditedModel.StartAsync();
        Task<string> AuthorAsync(string name) => Entries.CreateAndPublishAsync(older, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = name } });
        async Task<string> ReferrerAsync(string author)
        {
            var hero = Hero("a", "One");
            hero["fields"]!["by"] = author;
            return await NoteAsync(older, "By " + author, new() { ["sections"] = new JsonArray(hero) });
        }
        var (gone, live) = (await AuthorAsync("Gone"), await AuthorAsync("Live"));
        var (first, other) = (await ReferrerAsync(gone), await ReferrerAsync(live));
        (await older.Authoring.PostConfirmed($"entries/{gone}/unpublish")).Expect(HttpStatusCode.OK);

        EditedModel.Use(m =>
        {
            Demanding(m);
            Retire(m);
        });
        await using var retired = await older.RestartAsync();
        await PublishesAsync(retired, first, new() { ["tagline"] = "Again" });
        await PublishesAsync(retired, other, new() { ["tagline"] = "Again" });
        (await retired.Authoring.PostConfirmed($"entries/{live}/unpublish")).Expect(HttpStatusCode.OK);

        EditedModel.Use(Demanding);
        await using var host = await retired.RestartAsync();
        (await Cs.PatchAsync(host, first, null, new JsonObject { ["tagline"] = "Writable" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{first}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive");
        await PublishesAsync(host, first, new() { ["sections"] = new JsonArray() });
    }

    /// <summary>
    /// A field being retired, made writable again, made required or renamed counts for the references published before it, without their entries being
    /// published again: what a retired field holds may stop being live, and what a live required one holds may not. An entry's own field, one
    /// in a plain object or a list of them, and one in a component, in a list or rich text, where another component's field of the same key is optional. A new field may take the renamed
    /// one's earlier key (<c>reused</c>), after the rename or in the same deploy: what was published under that key is the renamed field's, and
    /// in the same deploy the new one's too, as no revision tells them apart.
    /// </summary>
    [Theory]
    [InlineData("own", "retired")]
    [InlineData("own", "writable")]
    [InlineData("own", "required")]
    [InlineData("own", "renamed")]
    [InlineData("own", "reused")]
    [InlineData("own", "reusedAtOnce")]
    [InlineData("own", "reusedRequired")]
    [InlineData("own", "reusedRequiredAtOnce")]
    [InlineData("object", "retired")]
    [InlineData("object", "writable")]
    [InlineData("object", "required")]
    [InlineData("object", "renamed")]
    [InlineData("object", "reused")]
    [InlineData("object", "reusedAtOnce")]
    [InlineData("object", "reusedRequired")]
    [InlineData("object", "reusedRequiredAtOnce")]
    [InlineData("component", "retired")]
    [InlineData("component", "writable")]
    [InlineData("component", "required")]
    [InlineData("component", "renamed")]
    [InlineData("component", "reused")]
    [InlineData("component", "reusedAtOnce")]
    [InlineData("component", "reusedRequired")]
    [InlineData("component", "reusedRequiredAtOnce")]
    [InlineData("list", "retired")]
    [InlineData("list", "required")]
    [InlineData("list", "reused")]
    [InlineData("list", "reusedAtOnce")]
    [InlineData("list", "reusedRequired")]
    [InlineData("richText", "retired")]
    [InlineData("richText", "required")]
    [InlineData("richText", "reused")]
    [InlineData("richText", "reusedAtOnce")]
    [InlineData("richText", "reusedRequired")]
    public async Task What_a_reference_requires_follows_the_model_without_publishing_again(string where, string change)
    {
        static JsonArray Of(JsonObject m, string name) => m["objects"]!.AsArray().Single(o => (string?)o!["name"] == name)!["fields"]!.AsArray();
        var embedded = where is "component" or "richText";
        static JsonObject Reference(JsonObject m, bool required = false)
        {
            var by = EditedModel.Field(m, "article", "related").DeepClone().AsObject();
            by["key"] = "by";
            by["localized"] = false;
            by["targets"] = new JsonArray("author");
            if (required)
            {
                Required(by);
            }
            return by;
        }
        // reused: whether the field that takes the renamed one's earlier key is required; null without one.
        void Model(JsonObject m, bool required, bool retired, bool renamed = false, bool? reused = null)
        {
            var by = Reference(m, required);
            var fresh = reused is { } demands ? new[] { Reference(m, demands) } : [];
            if (renamed)
            {
                by["key"] = "writer";
                by["renamedFrom"] = new JsonArray("by");
            }
            JsonObject holder;
            if (where == "own")
            {
                SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(holder = by);
                fresh.ToList().ForEach(SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add);
            }
            else if (!embedded)
            {
                holder = (where == "object" ? EditedModel.Field(m, "article", "seo") : EditedModel.Field(m, "landingPage", "links")).DeepClone().AsObject();
                holder["localized"] = false;
                SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(holder);
                var fields = Of(m, where == "object" ? "SeoMeta" : "LinkItem");
                fields.Add(by);
                fresh.ToList().ForEach(fields.Add);
            }
            else
            {
                holder = EditedModel.Field(m, "note", "sections");
                if (where == "richText")
                {
                    SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(holder = EditedModel.Field(m, "landingPage", "content").DeepClone().AsObject());
                }
                SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(by);
                fresh.ToList().ForEach(SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add);
                SchemaPlanTests.Type(m, "faq")["fields"]!.AsArray().Add(Reference(m));
            }
            if (retired)
            {
                holder["retired"] = true;
            }
        }
        JsonObject Holding(string author, string? writer = null)
        {
            var values = new JsonObject { ["by"] = author };
            if (writer is not null)
            {
                values["writer"] = writer;
            }
            if (where == "own")
            {
                return values;
            }
            if (where == "object")
            {
                return new() { ["seo"] = values };
            }
            if (where == "list")
            {
                (values["label"], values["target"]) = ("One", Link());
                return new() { ["links"] = new JsonArray(new JsonObject { ["key"] = "a", ["fields"] = values }) };
            }
            var hero = Hero("a", "One");
            foreach (var (key, value) in values)
            {
                hero["fields"]![key] = value?.DeepClone();
            }
            return Embedded(hero);
        }
        JsonObject Embedded(JsonObject component)
        {
            if (where == "component")
            {
                return new() { ["sections"] = new JsonArray(component) };
            }
            var attrs = new JsonObject { ["key"] = (string?)component["key"], ["componentType"] = (string?)component["type"], ["fields"] = component["fields"]!.DeepClone() };
            return new()
            {
                ["content"] = new JsonObject
                {
                    ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray(new JsonObject { ["type"] = "component", ["attrs"] = attrs }),
                },
            };
        }
        // What entries.whereUsed says of the one published reference to an entry, or of the two fields that both have it.
        static async Task<bool> RequiredAsync(AroniaTestHost host, string author, int fields = 1)
        {
            var items = (await host.Authoring.GetJson($"entries/{author}/references?published=true")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.Equal(fields, items.Count);
            return items.Any(i => (bool)i!["required"]!);
        }

        ((bool Required, bool Retired) before, (bool Required, bool Retired) after) = change switch
        {
            "retired" => ((true, false), (true, true)),
            "writable" => ((true, true), (true, false)),
            "required" => ((false, false), (true, false)),
            "reusedRequired" or "reusedRequiredAtOnce" => ((false, false), (false, false)),
            _ => ((true, false), (true, false)),
        };
        var (reuses, atOnce) = (change.StartsWith("reused", StringComparison.Ordinal), change.EndsWith("AtOnce", StringComparison.Ordinal));
        // Published while the field is still written: a retired one takes no value.
        EditedModel.Use(m => Model(m, before.Required, retired: false));
        await using var first = await EditedModel.StartAsync();
        var authors = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            authors.Add(await Entries.CreateAndPublishAsync(first, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Author " + i } }));
        }
        var note = await NoteAsync(first, "Note", Holding(authors[0]));
        if (embedded)
        {
            // Another component's field of the same key, optional whatever the model.
            var faq = EmptyFaq("b");
            faq["fields"]!["by"] = authors[1];
            await NoteAsync(first, "Faq", Embedded(faq));
        }
        EditedModel.Use(m => Model(m, before.Required, before.Retired));
        await using var second = await first.RestartAsync();
        await PublishesAsync(second, note, new() { ["tagline"] = "Again" });
        Assert.Equal(before is { Required: true, Retired: false }, await RequiredAsync(second, authors[0]));

        EditedModel.Use(m =>
        {
            Model(m, after.Required, after.Retired, renamed: change == "renamed" || reuses, reused: atOnce ? !after.Required : null);
            // Never a model the database had before, which would be an older one.
            EditedModel.Field(m, "note", "tagline")["constraints"] = new JsonObject { ["maxLength"] = 500 };
        });
        await using var third = await second.RestartAsync();
        if (change == "required")
        {
            // Its targets are held at once, so the plan says so.
            var step = (await AppliedStepsAsync(third)).Single(s => (string?)s!["kind"] == "require")!;
            Assert.Contains("can't be unpublished or deleted from then on", (string?)step["description"], StringComparison.Ordinal);
        }
        if (reuses && !atOnce)
        {
            EditedModel.Use(m => Model(m, after.Required, retired: false, renamed: true, reused: !after.Required));
        }
        await using var host = await third.RestartAsync();
        if (reuses)
        {
            // Published since, each field holds its own.
            await NoteAsync(host, "Since", Holding(authors[2], writer: authors[3]));
            var (optional, demanded) = after.Required ? (authors[2], authors[3]) : (authors[3], authors[2]);
            Assert.False(await RequiredAsync(host, optional));
            Assert.True(await RequiredAsync(host, demanded));
            (await host.Authoring.PostConfirmed($"entries/{optional}/unpublish")).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostConfirmed($"entries/{demanded}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
        }
        // Reused after the rename, the key's new field never had the value published before; at once, nothing tells, so both have it.
        var free = change == "reusedRequired" || after.Retired;
        if (embedded)
        {
            (await host.Authoring.PostConfirmed($"entries/{authors[1]}/unpublish")).Expect(HttpStatusCode.OK);
            Assert.False(await RequiredAsync(host, authors[1]));
        }
        if (free)
        {
            (await host.Authoring.PostConfirmed($"entries/{authors[0]}/unpublish")).Expect(HttpStatusCode.OK);
        }
        foreach (var verb in free ? [] : new[] { "unpublish", "delete" })
        {
            var refused = (await host.Authoring.PostConfirmed($"entries/{authors[0]}/{verb}")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
            Assert.Contains(note, (string?)refused["errors"]![0]!["message"], StringComparison.Ordinal);
        }
        Assert.Equal(!free, await RequiredAsync(host, authors[0], fields: atOnce ? 2 : 1));
    }

    /// <summary>
    /// A new component type may take a renamed one's earlier key, as a field may: what was published under it is still served as the renamed
    /// type, so its required reference keeps its target.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_component_types_reused_key_leaves_the_renamed_types_required_reference_held(bool atOnce)
    {
        static void Model(JsonObject m, bool renamed, bool reused)
        {
            var by = EditedModel.Field(m, "article", "related").DeepClone().AsObject();
            (by["key"], by["localized"], by["targets"]) = ("by", false, new JsonArray("author"));
            var hero = SchemaPlanTests.Type(m, "hero");
            var fresh = hero.DeepClone().AsObject();
            fresh["fields"]!.AsArray().Add(by.DeepClone());
            Required(by);
            hero["fields"]!.AsArray().Add(by);
            if (renamed)
            {
                EditedModel.RenameType(m, "hero", "banner");
            }
            if (reused)
            {
                m["types"]!.AsArray().Add(fresh);
            }
        }
        EditedModel.Use(m => Model(m, renamed: false, reused: false));
        await using var first = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(first, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Author" } });
        var hero = Hero("a", "One");
        hero["fields"]!["by"] = author;
        var note = await NoteAsync(first, "Note", new() { ["sections"] = new JsonArray(hero) });

        EditedModel.Use(m => Model(m, renamed: true, reused: atOnce));
        await using var second = await first.RestartAsync();
        EditedModel.Use(m => Model(m, renamed: true, reused: true));
        await using var host = await second.RestartAsync();

        var refused = (await host.Authoring.PostConfirmed($"entries/{author}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
        Assert.Contains(note, (string?)refused["errors"]![0]!["message"], StringComparison.Ordinal);
    }

    /// <summary>
    /// A changeset that takes entries down, or gives them fewer readers, reads what lists them once however many it holds, where only the values say
    /// whether a component's reference is required (another component's field of the same key is).
    /// </summary>
    [Theory]
    [InlineData("unpublish")]
    [InlineData("visibility")]
    public async Task Taking_down_or_narrowing_many_entries_does_not_read_what_lists_them_for_each(string verb)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; what is read and written is decided in the core, for both storages.");
        EditedModel.Use(m =>
        {
            Demanding(m);
            var by = EditedModel.Field(m, "hero", "by").DeepClone().AsObject();
            by["required"] = false;
            by["nullable"] = true;
            SchemaPlanTests.Type(m, "faq")["fields"]!.AsArray().Add(by);
        });
        await using var host = await EditedModel.StartAsync();
        var extra = new Dictionary<int, long>();
        foreach (var size in new[] { 5, 40 })
        {
            var trips = new List<long>();
            foreach (var listed in new[] { false, true })
            {
                var changeset = await Cs.CreateAsync(host);
                var authors = new List<string>();
                for (var i = 0; i < size; i++)
                {
                    authors.Add(await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = $"Author {changeset} {i}" } }));
                }
                for (var i = 0; i < 3; i++)
                {
                    await NoteAsync(host, "Listing", new()
                    {
                        ["sections"] = new JsonArray([.. authors.Select((author, n) =>
                        {
                            var faq = EmptyFaq($"k{n}");
                            faq["fields"]!["by"] = listed ? author : null;
                            return (JsonNode)faq;
                        })]),
                    });
                }
                foreach (var author in authors)
                {
                    var body = new JsonObject { ["changeset"] = changeset };
                    if (verb == "visibility")
                    {
                        body["visibility"] = new JsonArray("members");
                    }
                    (await host.Authoring.PostConfirmed($"entries/{author}/{verb}", body)).Expect(HttpStatusCode.OK);
                }
                trips.Add(await DerivedDraftRouteTests.RoundTripsAsync(host, async () =>
                    (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK)));
            }
            extra[size] = trips[1] - trips[0];
        }
        Assert.Equal(extra[5], extra[40]);
        // The three versions that list them, in one statement each time the publish runs: for its confirm token, and with it.
        Assert.Equal(2, extra[5]);
    }

    /// <summary>
    /// During a deploy both models' hosts read the content: one on the older model holds live what its own model requires, though the newer
    /// one retired it, and what only the newer one does, in a field the older one doesn't know.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_older_host_keeps_live_what_either_model_requires(bool retires)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, RunningHostTests.Skip);
        EditedModel.Use(retires ? Demanding : _ => { });
        await using var older = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(older, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Author" } });
        var hero = Hero("a", "One");
        hero["fields"]!["by"] = author;
        var sections = new JsonObject { ["sections"] = new JsonArray(hero) };
        if (retires)
        {
            await NoteAsync(older, "Note", sections);
        }
        EditedModel.Use(m =>
        {
            Demanding(m);
            if (retires)
            {
                Retire(m);
            }
        });
        await using var newer = await older.StartReplicaAsync(new Dictionary<string, string?>());
        if (!retires)
        {
            await NoteAsync(newer, "Note", sections);
        }
        await RunningHostTests.FollowAsync(older);
        (await older.Authoring.PostConfirmed($"entries/{author}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
        if (retires)
        {
            (await newer.Authoring.PostConfirmed($"entries/{author}/unpublish")).Expect(HttpStatusCode.OK);
        }
    }

    /// <summary>
    /// A type with [Computed] values publishes too when a required value is missing inside a retired field. A getter that fails is still a
    /// problem: one that needs a retired field's missing value reads null there, as the C# type otherwise never does.
    /// </summary>
    [Fact]
    public async Task A_value_missing_in_a_retired_field_doesnt_keep_computed_values_from_being_computed()
    {
        static JsonObject Label(JsonObject m) =>
            m["objects"]!.AsArray().Single(o => (string?)o!["name"] == "LinkItem")!["fields"]!.AsArray().Single(f => (string?)f!["key"] == "label")!.AsObject();
        static void Optional(JsonObject field)
        {
            field["required"] = false;
            field["nullable"] = true;
        }
        EditedModel.Use(m =>
        {
            // Neither value required yet, and nothing computed: the C# type demands both.
            Optional(Label(m));
            Optional(EditedModel.Field(m, "landingPage", "heading"));
            SchemaPlanTests.Type(m, "landingPage")["computed"] = new JsonArray();
        });
        await using var older = await EditedModel.StartAsync();
        static JsonObject Page(string slug, string? heading, string parent) => new()
        {
            ["type"] = "landingPage", ["site"] = "main", ["locale"] = "en", ["parent"] = parent,
            ["fields"] = new JsonObject
            {
                ["slug"] = slug, ["heading"] = heading, ["publishedOn"] = "2026-01-01",
                ["links"] = new JsonArray(new JsonObject { ["key"] = "a", ["fields"] = new JsonObject { ["target"] = Link() } }),
            },
        };
        var root = await Entries.CreateAndPublishAsync(older, new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["locale"] = "en", ["fields"] = new JsonObject { ["slug"] = "root", ["heading"] = "Root", ["publishedOn"] = "2026-01-01" },
        });
        var page = await Entries.CreateAndPublishAsync(older, Page("page", "Hello", root));
        // Only a draft: applying the next model computes the values of what is published.
        var untitled = (string)(await older.Authoring.PostJson("entries", Page("untitled", null, root))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

        EditedModel.Use(m =>
        {
            EditedModel.Field(m, "landingPage", "links")["retired"] = true;
            EditedModel.Field(m, "landingPage", "heading")["retired"] = true;
        });
        await using var host = await older.RestartAsync();
        Assert.Equal(0, (await AppliedStepsAsync(host)).Sum(s => (int?)s!["affectedCount"] ?? 0));
        var written = (await Cs.PatchAsync(host, page, null, new JsonObject { ["tagline"] = "Again" })).Expect(HttpStatusCode.OK).Json;
        // The draft computes them as publishing will.
        Assert.Equal("HELLO", (string?)written["entry"]!["fields"]!["headingUpper"]);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        var served = (await host.Query.GetJson($"entries/{page}?site=main&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal(("Again", "HELLO", 0), ((string?)served["tagline"], (string?)served["headingUpper"], (int?)served["words"]));

        written = (await Cs.PatchAsync(host, untitled, null, new JsonObject { ["tagline"] = "Again" })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(written["entry"]!["fields"]!["headingUpper"]);
        var refused = (await host.Authoring.PostJson($"entries/{untitled}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains("couldn't compute", (string?)refused["detail"], StringComparison.Ordinal);
        Assert.Contains("/fields/headingUpper", refused["errors"]!.AsArray().Select(e => (string?)e!["pointer"]));
    }
}
