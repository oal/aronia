using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations.Changesets;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;

namespace Aronia.IntegrationTests;

/// <summary>
/// Published values a field no longer takes (#304): component types, rich-text nodes and marks, and reference targets. The plan
/// lists them, publishing refuses them, and nothing else does: what is published stays served until it is published again.
/// </summary>
public sealed class DisallowedValuesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Text(string text, string? mark = null)
    {
        var node = new JsonObject { ["type"] = "text", ["text"] = text };
        if (mark is not null)
        {
            node["marks"] = new JsonArray(new JsonObject { ["type"] = mark });
        }
        return node;
    }

    private static JsonObject Paragraph(string? mark = null) => new() { ["type"] = "paragraph", ["content"] = new JsonArray(Text("Words", mark)) };

    private static JsonObject Heading() =>
        new() { ["type"] = "heading", ["attrs"] = new JsonObject { ["level"] = 2 }, ["content"] = new JsonArray(Text("A heading")) };

    private static JsonObject Doc(params JsonObject[] blocks) =>
        new() { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray([.. blocks]) };

    private static JsonObject Hero(string key = "h") => new() { ["type"] = "hero", ["key"] = key, ["fields"] = new JsonObject { ["headline"] = "Ride" } };

    private static JsonObject Faq(JsonObject answer) => new()
    {
        ["type"] = "faq", ["key"] = "f",
        ["fields"] = new JsonObject
        {
            ["items"] = new JsonArray(new JsonObject { ["type"] = "faqItem", ["key"] = "i", ["fields"] = new JsonObject { ["question"] = "Why?", ["answer"] = answer } }),
        },
    };

    private static JsonObject Note(string heading, JsonObject extra)
    {
        var fields = new JsonObject { ["heading"] = heading };
        foreach (var (key, value) in extra)
        {
            fields[key] = value?.DeepClone();
        }
        return new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = fields };
    }

    /// <summary>Fewer component types, nodes, marks and targets, in entries' own fields and inside components.</summary>
    private static void Tightened(JsonObject m)
    {
        static JsonObject Paragraphs() => new() { ["nodes"] = new JsonArray("paragraph"), ["marks"] = new JsonArray("italic") };
        EditedModel.Field(m, "note", "sections")["components"] = new JsonArray("faq");
        EditedModel.Field(m, "note", "blocks")["components"] = new JsonArray("faq");
        EditedModel.Field(m, "article", "feature")["components"] = new JsonArray("faq");
        EditedModel.Field(m, "article", "related")["targets"] = new JsonArray("landingPage");
        EditedModel.Field(m, "article", "tags")["targets"] = new JsonArray("author");
        EditedModel.Field(m, "landingPage", "content")["components"] = new JsonArray("faq");
        EditedModel.Field(m, "landingPage", "body")["allow"] = Paragraphs();
        EditedModel.Field(m, "faqItem", "answer")["allow"] = Paragraphs();
    }

    private static async Task<JsonArray> AppliedStepsAsync(AroniaTestHost host) =>
        JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT plan::text FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1"))!)!["steps"]!.AsArray();

    [Fact]
    public async Task The_plan_lists_the_published_entries_that_publishing_then_refuses()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var (author, docs) = await Entries.DocsRootAsync(older);
        var tag = await Entries.CreateAndPublishAsync(older, new JsonObject { ["type"] = "tag", ["locale"] = "en", ["fields"] = new JsonObject { ["label"] = "Bikes" } });
        var home = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("home", site: "main"));
        Task<string> NoteAsync(string heading, JsonObject extra) => Entries.CreateAndPublishAsync(older, Note(heading, extra));
        Task<string> PageAsync(string slug, JsonObject extra) => Entries.CreateAndPublishAsync(older, Entries.LandingPage(slug, slug, "main", home, extra));
        Task<string> ArticleAsync(string slug, JsonObject extra) => Entries.CreateAndPublishAsync(older, Entries.Article(slug, slug, author, docs, extra: extra));

        // Each broken entry, the step that lists it, and where its value is. A publish checks the parts it publishes, so the edit is in the value's.
        static JsonObject EditFor(string step) => step switch
        {
            "note.sections" or "faqItem.answer" => new() { ["tagline"] = "Again" },
            "article.related" or "article.tags" => new() { ["publishedOn"] = "2027-04-01" },
            _ => new() { ["heading"] = "Again" },
        };
        var broken = new Dictionary<string, (string Step, string Path, string Says)>
        {
            [await NoteAsync("Section", new() { ["sections"] = new JsonArray(Faq(Doc(Paragraph())), Hero()) })] = ("note.sections", "/fields/sections/1/type", "'hero'"),
            [await NoteAsync("Block", new() { ["blocks"] = new JsonArray(Hero()) })] = ("note.blocks", "/fields/blocks/0/type", "'hero'"),
            [await NoteAsync("Nested", new() { ["sections"] = new JsonArray(Faq(Doc(Paragraph(), Heading()))) })] =
                ("faqItem.answer", "/fields/sections/0/fields/items/0/fields/answer/content/1", "'heading' nodes"),
            [await PageAsync("component", new() { ["content"] = Doc(Paragraph(), new() { ["type"] = "component", ["attrs"] = new JsonObject { ["componentType"] = "hero", ["key"] = "r", ["fields"] = new JsonObject { ["headline"] = "Ride" } } }) })] =
                ("landingPage.content", "/fields/content/content/1/attrs/componentType", "'hero'"),
            [await PageAsync("node", new() { ["body"] = Doc(Heading()) })] = ("landingPage.body", "/fields/body/content/0", "'heading' nodes"),
            [await PageAsync("mark", new() { ["body"] = Doc(Paragraph("bold")) })] = ("landingPage.body", "/fields/body/content/0/content/0/marks/0", "'bold' marks"),
            [await ArticleAsync("feature", new() { ["feature"] = Hero() })] = ("article.feature", "/fields/feature/type", "'hero'"),
            [await ArticleAsync("related", new() { ["related"] = docs })] = ("article.related", "/fields/related", "'article'"),
            [await ArticleAsync("tags", new() { ["tags"] = new JsonArray(tag) })] = ("article.tags", "/fields/tags/0", "'tag'"),
        };
        var fine = new List<string>
        {
            await NoteAsync("Fine", new() { ["sections"] = new JsonArray(Faq(Doc(Paragraph("italic")))), ["blocks"] = new JsonArray(Faq(Doc(Paragraph()))) }),
            await PageAsync("fine", new() { ["body"] = Doc(Paragraph("italic")), ["content"] = Doc(Heading()) }),
            await ArticleAsync("fine", new() { ["sections"] = new JsonArray(Hero()) }),
        };

        EditedModel.Use(Tightened);
        await using var host = await older.RestartAsync();

        var steps = (await AppliedStepsAsync(host)).Where(s => s!["affectedCount"] is not null).ToDictionary(s => $"{s!["type"]}.{s["field"]}", s => s!);
        foreach (var expected in broken.GroupBy(b => b.Value.Step, b => b.Key))
        {
            Assert.Equal(expected.Order(StringComparer.Ordinal), JsonAssert.Strings(steps[expected.Key]["affected"]).Order(StringComparer.Ordinal));
            Assert.Equal(expected.Count(), (int)steps[expected.Key]["affectedCount"]!);
        }
        // Nothing else: every entry a step lists is one of the broken ones.
        Assert.Equal(broken.Count, steps.Values.Sum(s => (int)s["affectedCount"]!));

        foreach (var (entry, (step, path, says)) in broken)
        {
            // The draft write warns; publishing refuses, a dry run too.
            var written = (await Cs.PatchAsync(host, entry, null, EditFor(step))).Expect(HttpStatusCode.OK).Json;
            Assert.Contains(written["warnings"]!.AsArray(), w => (string?)w!["path"] == path && (string?)w["code"] == "fieldInvalid");
            foreach (var dryRun in new[] { "?dryRun=true", "" })
            {
                var refused = (await host.Authoring.PostJson($"entries/{entry}/publish{dryRun}")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
                var error = Assert.Single(refused["errors"]!.AsArray())!;
                Assert.Equal((path, "fieldInvalid"), ((string?)error["pointer"], (string?)error["code"]));
                Assert.Contains(says, (string?)error["message"], StringComparison.Ordinal);
            }
        }
        foreach (var entry in fine)
        {
            (await Cs.PatchAsync(host, entry, null, new JsonObject { ["heading"] = "Again" })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task Changesets_and_scheduled_publishes_refuse_the_values_until_they_are_gone()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var note = await Entries.CreateAndPublishAsync(older, Note("Section", new() { ["sections"] = new JsonArray(Hero("a"), Faq(Doc(Paragraph()))) }));
        var other = await Entries.CreateAndPublishAsync(older, Note("Other", new()));
        var scheduled = await Cs.CreateAsync(older, "Scheduled");
        (await Cs.PatchAsync(older, note, scheduled, new JsonObject { ["tagline"] = "Scheduled" })).Expect(HttpStatusCode.OK);
        (await older.Authoring.PostJson($"changesets/{scheduled}/schedule", new JsonObject { ["publishAt"] = older.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);

        EditedModel.Use(Tightened);
        await using var host = await older.RestartAsync();

        // A scheduled changeset that fails anyway doesn't block other work.
        (await Cs.PatchAsync(host, other, null, new JsonObject { ["heading"] = "Unrelated" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{other}/publish")).Expect(HttpStatusCode.OK);

        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, note, changeset, new JsonObject { ["tagline"] = "Campaign" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, other, changeset, new JsonObject { ["heading"] = "Campaign" })).Expect(HttpStatusCode.OK);
        var validated = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validated["valid"]!);
        var problem = Assert.Single(validated["problems"]!.AsArray())!;
        Assert.Equal(note, (string?)problem["entry"]);
        Assert.Contains("/fields/sections/0/type", problem.ToJsonString(), StringComparison.Ordinal);
        foreach (var dryRun in new[] { "?dryRun=true", "" })
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/publish{dryRun}")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        }
        Assert.Equal("Unrelated", (string?)(await host.Query.GetJson($"entries/{other}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!["heading"]);

        // The scheduled one fails when it comes due, and what was published is still served.
        host.Clock.Advance(TimeSpan.FromHours(2));
        await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct);
        Assert.Equal("failed", (string?)(await Cs.GetAsync(host, scheduled))["state"]);
        var served = (await host.Query.GetJson($"entries/{note}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal(("Welcome", 2), ((string?)served["tagline"], served["sections"]!.AsArray().Count));

        // Without the component, the changeset publishes.
        (await host.Authoring.PatchJson($"entries/{note}", new JsonObject
        {
            ["changeset"] = changeset,
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "sections", ["key"] = "a" }),
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        served = (await host.Query.GetJson($"entries/{note}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("faq", (string?)Assert.Single(served["sections"]!.AsArray())!["type"]);
    }

    /// <summary>What publishes no values of the entry doesn't look at them: moves (its own and its parents'), taking it down, deleting and restoring.</summary>
    [Fact]
    public async Task An_entry_with_such_values_can_still_be_moved_and_taken_down()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var home = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("home", site: "main"));
        var section = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("section", site: "main", parent: home));
        var page = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("page", "Page", "main", section, new() { ["body"] = Doc(Heading()) }));
        EditedModel.Use(Tightened);
        await using var host = await older.RestartAsync();

        // A parent's new address moves the page's.
        (await Cs.PatchAsync(host, section, null, new JsonObject { ["slug"] = "renamed" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{section}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(page, await Routes.EntryAtAsync(host, "/renamed/page"));
        (await host.Authoring.PostConfirmed($"entries/{page}/move", new JsonObject { ["parent"] = home })).Expect(HttpStatusCode.OK);
        Assert.Equal(page, await Routes.EntryAtAsync(host, "/page"));

        // Through a changeset too.
        var changeset = await Cs.CreateAsync(host);
        (await host.Authoring.PostJson($"entries/{page}/move", new JsonObject { ["parent"] = section, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(page, await Routes.EntryAtAsync(host, "/renamed/page"));

        (await host.Authoring.PostConfirmed($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        (await host.Authoring.PostConfirmed($"entries/{page}/delete")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/restore")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["body"] = Doc(Paragraph()) })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
    }

    /// <summary>
    /// A plan that moves the pages' URLs and renames the types their values name applies over such values, and types renamed are the
    /// same types: a reference or component stored under the earlier key isn't listed or refused, also once [RenamedFrom] is gone.
    /// </summary>
    [Fact]
    public async Task A_plan_reroutes_pages_with_such_values_and_reads_renamed_types_under_their_keys()
    {
        static void Before(JsonObject m)
        {
            EditedModel.Field(m, "article", "tags")["targets"] = new JsonArray("author", "tag");
            // Its getters read the page as the C# type, which has the types under their old names.
            SchemaPlanTests.Type(m, "article").Remove("computed");
        }
        static void Renamed(JsonObject m)
        {
            Before(m);
            EditedModel.RenameType(m, "tag", "topic");
            EditedModel.RenameType(m, "hero", "banner");
            EditedModel.Field(m, "article", "tags")["targets"] = new JsonArray("topic");
            EditedModel.Field(m, "article", "sections")["components"] = new JsonArray("banner");
            EditedModel.Field(m, "story", "heading")["constraints"] = new JsonObject { ["maxLength"] = 200 };
            EditedModel.Field(m, "product", "category")["targets"] = new JsonArray("category");
            // The products' pattern gets another segment.
            var tokens = SchemaPlanTests.Type(m, "product")["route"]!["tokens"]!.AsArray();
            tokens[0] = JsonNode.Parse(tokens[0]!.ToJsonString().Replace("products", "shop", StringComparison.Ordinal));
        }
        static JsonObject WithBody(JsonObject m)
        {
            // Products have rich text, which takes fewer nodes later.
            var body = EditedModel.Field(m, "landingPage", "body").DeepClone();
            SchemaPlanTests.Type(m, "product")["fields"]!.AsArray().Add(body);
            return m;
        }
        EditedModel.Use(m => Before(WithBody(m)));
        await using var older = await EditedModel.StartAsync();
        var (author, docs) = await Entries.DocsRootAsync(older);
        var tag = await Entries.CreateAndPublishAsync(older, new JsonObject { ["type"] = "tag", ["locale"] = "en", ["fields"] = new JsonObject { ["label"] = "Bikes" } });
        var tagged = await Entries.CreateAndPublishAsync(older, Entries.Article("tagged", "Tagged", author, docs, extra: new() { ["tags"] = new JsonArray(tag), ["sections"] = new JsonArray(Hero()) }));
        var wrong = await Entries.CreateAndPublishAsync(older, Entries.Article("wrong", "Wrong", author, docs, extra: new() { ["tags"] = new JsonArray(tag, author) }));
        var bikes = await Entries.CreateAndPublishAsync(older, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } });
        var product = await Entries.CreateAndPublishAsync(older, new JsonObject
        {
            ["type"] = "product", ["site"] = "main",
            ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Roadster", ["category"] = bikes, ["body"] = Doc(Heading()) },
        });
        Assert.Equal(product, await Routes.EntryAtAsync(older, "/products/bikes/roadster"));

        void Narrowed(JsonObject m)
        {
            Renamed(WithBody(m));
            EditedModel.Field(m, "product", "body")["allow"] = new JsonObject { ["nodes"] = new JsonArray("paragraph"), ["marks"] = new JsonArray() };
        }
        EditedModel.Use(Narrowed);
        await using var second = await older.RestartAsync();
        Assert.Equal(product, await Routes.EntryAtAsync(second, "/shop/bikes/roadster"));
        var steps = await AppliedStepsAsync(second);
        string[] Affected(string type, string field) =>
            [.. JsonAssert.Strings(steps.Single(s => (string?)s!["kind"] == "alterField" && (string?)s["type"] == type && (string?)s["field"] == field)!["affected"]).OfType<string>()];
        Assert.Equal([wrong], Affected("article", "tags"));
        Assert.Equal([product], Affected("product", "body"));

        // The history alone knows the earlier keys now.
        EditedModel.Use(m =>
        {
            Narrowed(m);
            SchemaPlanTests.Type(m, "topic").Remove("renamedFrom");
            SchemaPlanTests.Type(m, "banner").Remove("renamedFrom");
        });
        await using var host = await second.RestartAsync();
        foreach (var entry in new[] { tagged, wrong })
        {
            (await Cs.PatchAsync(host, entry, null, new JsonObject { ["publishedOn"] = "2027-04-01" })).Expect(HttpStatusCode.OK);
        }
        (await host.Authoring.PostJson($"entries/{tagged}/publish")).Expect(HttpStatusCode.OK);
        var refused = (await host.Authoring.PostJson($"entries/{wrong}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/tags/1", (string?)Assert.Single(refused["errors"]!.AsArray())!["pointer"]);
    }

    /// <summary>
    /// A retired field can't be written, so a value it no longer takes can't be changed either: it doesn't stop the rest of its part from
    /// publishing, and the plan doesn't list it, whether the field is an entry's own, inside a component, or around the one that takes fewer.
    /// </summary>
    [Fact]
    public async Task Values_of_retired_fields_are_neither_listed_nor_refused()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var own = await Entries.CreateAndPublishAsync(older, Note("Own", new() { ["sections"] = new JsonArray(Hero()) }));
        var around = await Entries.CreateAndPublishAsync(older, Note("Around", new() { ["sections"] = new JsonArray(Faq(Doc(Heading()))) }));
        var nested = await Entries.CreateAndPublishAsync(older, Note("Nested", new() { ["blocks"] = new JsonArray(Faq(Doc(Paragraph("bold")))) }));

        static void Retired(JsonObject m) => EditedModel.Field(m, "note", "sections")["retired"] = true;
        EditedModel.Use(Retired);
        await using var second = await older.RestartAsync();
        EditedModel.Use(m =>
        {
            Tightened(m);
            Retired(m);
            EditedModel.Field(m, "note", "blocks")["components"] = new JsonArray("hero", "faq");
        });
        await using var third = await second.RestartAsync();
        var steps = await AppliedStepsAsync(third);
        Assert.Equal(0, (int)Step("note", "sections")["affectedCount"]!);
        // Inside the retired field the narrower one isn't listed; in the one still written it is.
        Assert.Equal([nested], JsonAssert.Strings(Step("faqItem", "answer")["affected"]));

        foreach (var entry in new[] { own, around })
        {
            var written = (await Cs.PatchAsync(third, entry, null, new JsonObject { ["tagline"] = "Again" })).Expect(HttpStatusCode.OK).Json;
            Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "fieldInvalid");
            (await third.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
        }
        (await Cs.PatchAsync(third, nested, null, new JsonObject { ["heading"] = "Again" })).Expect(HttpStatusCode.OK);
        (await third.Authoring.PostJson($"entries/{nested}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");

        // The nested field retired too: nothing can change its value.
        void AnswerRetired(JsonObject m)
        {
            Tightened(m);
            Retired(m);
            EditedModel.Field(m, "note", "blocks")["components"] = new JsonArray("hero", "faq");
            EditedModel.Field(m, "faqItem", "answer")["retired"] = true;
        }
        EditedModel.Use(AnswerRetired);
        await using var fourth = await third.RestartAsync();
        (await fourth.Authoring.PostJson($"entries/{nested}/publish")).Expect(HttpStatusCode.OK);

        // Writable again, the rules hold again, and the plan says for which entries.
        EditedModel.Use(m =>
        {
            AnswerRetired(m);
            EditedModel.Field(m, "note", "sections").Remove("retired");
        });
        await using var host = await fourth.RestartAsync();
        steps = await AppliedStepsAsync(host);
        Assert.Equal([own], JsonAssert.Strings(Step("note", "sections")["affected"]));
        (await Cs.PatchAsync(host, own, null, new JsonObject { ["tagline"] = "Once more" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{own}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");

        JsonNode Step(string type, string field) =>
            steps.Single(s => (string?)s!["kind"] == "alterField" && (string?)s["type"] == type && (string?)s["field"] == field)!;
    }

    /// <summary>
    /// Making a field writable again makes the rules hold for everything inside it, whatever plan narrowed them: its step lists the entries
    /// a deeper value then refuses, once each, in a type's field, a plain object's and one inside itself.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_field_made_writable_again_lists_the_values_refused_deeper_inside_it(bool narrowedBefore)
    {
        // A plain object that holds components, and a component that holds rich text and itself.
        static void Before(JsonObject m)
        {
            var cards = EditedModel.Field(m, "article", "sections").DeepClone().AsObject();
            cards["key"] = "cards";
            cards.Remove("localized");
            SeoMeta(m).Add(cards);
            SchemaPlanTests.Type(m, "menuItem")["fields"]!.AsArray().Add(EditedModel.Field(m, "faqItem", "answer").DeepClone());
            EditedModel.Field(m, "menuItem", "answer").Remove("required");
        }
        static void Retired(JsonObject m)
        {
            Before(m);
            foreach (var field in Outer(m))
            {
                field["retired"] = true;
            }
        }
        static void Narrow(JsonObject m)
        {
            foreach (var type in new[] { "faqItem", "menuItem" })
            {
                EditedModel.Field(m, type, "answer")["allow"] = new JsonObject { ["nodes"] = new JsonArray("paragraph"), ["marks"] = new JsonArray() };
            }
        }
        static JsonObject Item(string key, JsonObject answer, params JsonObject[] items) => new()
        {
            ["type"] = "menuItem", ["key"] = key, ["fields"] = new JsonObject { ["label"] = key, ["answer"] = answer, ["items"] = new JsonArray([.. items]) },
        };

        EditedModel.Use(Before);
        await using var older = await EditedModel.StartAsync();
        var (author, docs) = await Entries.DocsRootAsync(older);
        var second = Faq(Doc(Heading()));
        second["key"] = "g";
        second["fields"]!["items"]![0]!["key"] = "j";
        var deep = await Entries.CreateAndPublishAsync(older, Note("Deep", new() { ["sections"] = new JsonArray(Faq(Doc(Heading())), second) }));
        var elsewhere = await Entries.CreateAndPublishAsync(older, Note("Elsewhere", new() { ["sections"] = new JsonArray(Faq(Doc(Paragraph()))), ["blocks"] = new JsonArray(Faq(Doc(Heading()))) }));
        var inObject = await Entries.CreateAndPublishAsync(older, Entries.Article("object", "Object", author, docs, extra: new() { ["seo"] = new JsonObject { ["cards"] = new JsonArray(Faq(Doc(Heading()))) } }));
        var menu = await Entries.CreateAndPublishAsync(older, new JsonObject
        {
            ["type"] = "menu", ["site"] = "main", ["locale"] = "en",
            ["fields"] = new JsonObject { ["key"] = "main", ["items"] = new JsonArray(Item("a", Doc(Paragraph()), Item("b", Doc(Heading()), Item("c", Doc(Heading()))))) },
        });

        EditedModel.Use(Retired);
        await using var retired = await older.RestartAsync();
        if (narrowedBefore)
        {
            EditedModel.Use(m =>
            {
                Retired(m);
                Narrow(m);
            });
        }
        await using var narrowed = await retired.RestartAsync();
        if (narrowedBefore)
        {
            Assert.Equal([elsewhere], Affected(await AppliedStepsAsync(narrowed), "type", "faqItem", "answer"));
        }

        EditedModel.Use(m =>
        {
            Before(m);
            Narrow(m);
        });
        await using var host = await narrowed.RestartAsync();
        var steps = await AppliedStepsAsync(host);
        Assert.Equal([deep], Affected(steps, "type", "note", "sections"));
        Assert.Equal([inObject], Affected(steps, "object", "SeoMeta", "cards"));
        Assert.Equal([menu], Affected(steps, "type", "menuItem", "items"));
        if (!narrowedBefore)
        {
            // The narrower field's own step lists them too, each once.
            Assert.Equal(new[] { deep, elsewhere, inObject }.Order(StringComparer.Ordinal), Affected(steps, "type", "faqItem", "answer").Order(StringComparer.Ordinal));
        }

        (await Cs.PatchAsync(host, deep, null, new JsonObject { ["tagline"] = "Again" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, inObject, null, new JsonObject { ["heading"] = "Again" })).Expect(HttpStatusCode.OK);
        foreach (var (entry, path) in new[] { (deep, "/fields/sections/0/fields/items/0/fields/answer/content/0"), (inObject, "/fields/seo/cards/0/fields/items/0/fields/answer/content/0") })
        {
            var refused = (await host.Authoring.PostJson($"entries/{entry}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
            Assert.Equal(path, (string?)refused["errors"]![0]!["pointer"]);
        }

        static JsonArray SeoMeta(JsonObject m) => m["objects"]!.AsArray().Single(o => (string?)o!["name"] == "SeoMeta")!["fields"]!.AsArray();

        static JsonObject[] Outer(JsonObject m) =>
            [EditedModel.Field(m, "note", "sections"), EditedModel.Field(m, "menuItem", "items"), SeoMeta(m).Single(f => (string?)f!["key"] == "cards")!.AsObject()];
    }

    /// <summary>A field still retired inside one made writable again can't be changed, so its values stay unlisted and publishable.</summary>
    [Fact]
    public async Task A_field_still_retired_inside_one_made_writable_again_is_not_listed()
    {
        static void Answer(JsonObject m)
        {
            EditedModel.Field(m, "faqItem", "answer")["retired"] = true;
            EditedModel.Field(m, "faqItem", "answer")["allow"] = new JsonObject { ["nodes"] = new JsonArray("paragraph"), ["marks"] = new JsonArray() };
        }
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var note = await Entries.CreateAndPublishAsync(older, Note("Deep", new() { ["sections"] = new JsonArray(Faq(Doc(Heading()))) }));
        EditedModel.Use(m =>
        {
            Answer(m);
            EditedModel.Field(m, "note", "sections")["retired"] = true;
        });
        await using var second = await older.RestartAsync();
        EditedModel.Use(Answer);
        await using var host = await second.RestartAsync();
        Assert.Empty(Affected(await AppliedStepsAsync(host), "type", "note", "sections"));
        (await Cs.PatchAsync(host, note, null, new JsonObject { ["tagline"] = "Again" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{note}/publish")).Expect(HttpStatusCode.OK);
    }

    /// <summary>The entries a field's step lists, which are as many as it counts.</summary>
    private static string[] Affected(JsonArray steps, string holder, string name, string field)
    {
        var step = steps.Single(s => (string?)s!["kind"] == "alterField" && (string?)s[holder] == name && (string?)s["field"] == field)!;
        string[] affected = [.. JsonAssert.Strings(step["affected"]).OfType<string>()];
        Assert.Equal(affected.Length, (int)step["affectedCount"]!);
        return affected;
    }

    /// <summary>
    /// A type's earlier key given to a new type: references stored before the rename still name it, and point where they did. The
    /// target entry's own type decides then, for a draft's warnings, publishing (many at once too), a plan and the plan that renames.
    /// </summary>
    [Fact]
    public async Task References_to_a_renamed_type_count_after_its_earlier_key_is_a_new_types()
    {
        static void Renamed(JsonObject m)
        {
            EditedModel.RenameType(m, "tag", "topic");
            SchemaPlanTests.Type(m, "topic").Remove("renamedFrom");
        }
        static void Reused(JsonObject m)
        {
            var fresh = SchemaPlanTests.Type(m, "tag").DeepClone();
            Renamed(m);
            m["types"]!.AsArray().Add(fresh);
        }
        EditedModel.Use(m => EditedModel.Field(m, "article", "tags")["targets"] = new JsonArray("author", "tag"));
        await using var older = await EditedModel.StartAsync();
        var (author, docs) = await Entries.DocsRootAsync(older);
        async Task<string> TagAsync(AroniaTestHost on, string label) =>
            await Entries.CreateAndPublishAsync(on, new JsonObject { ["type"] = "tag", ["locale"] = "en", ["fields"] = new JsonObject { ["label"] = label } });
        var tag = await TagAsync(older, "Bikes");
        async Task<string> ArticleAsync(string slug, params string[] tags) =>
            await Entries.CreateAndPublishAsync(older, Entries.Article(slug, slug, author, docs, extra: new() { ["tags"] = new JsonArray([.. tags.Select(t => (JsonNode)t)]) }));
        var one = await ArticleAsync("one", tag);
        var two = await ArticleAsync("two", tag);
        var wrong = await ArticleAsync("wrong", tag, author);

        // The plan that renames the type, takes fewer targets.
        EditedModel.Use(m =>
        {
            EditedModel.RenameType(m, "tag", "topic");
            EditedModel.Field(m, "article", "tags")["targets"] = new JsonArray("author", "topic");
        });
        await using var second = await older.RestartAsync();
        EditedModel.Use(m =>
        {
            Reused(m);
            EditedModel.Field(m, "article", "tags")["targets"] = new JsonArray("topic");
        });
        // The new type under the earlier key arrives in the plan that takes fewer targets.
        await using var host = await second.RestartAsync();
        var step = (await AppliedStepsAsync(host)).Single(s => (string?)s!["kind"] == "alterField" && (string?)s["type"] == "article" && (string?)s["field"] == "tags")!;
        Assert.Equal([wrong], JsonAssert.Strings(step["affected"]));
        Assert.Equal("tag", await Database.ScalarTextAsync(host, "SELECT data -> 'tags' -> 0 ->> 'type' FROM aronia.versions WHERE entry_id = $1::uuid AND locale = '' ORDER BY number DESC LIMIT 1", one));

        var written = (await Cs.PatchAsync(host, one, null, new JsonObject { ["publishedOn"] = "2027-04-01" })).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "fieldInvalid");
        (await host.Authoring.PostJson($"entries/{one}/publish")).Expect(HttpStatusCode.OK);

        var changeset = await Cs.CreateAsync(host);
        foreach (var entry in new[] { two, wrong })
        {
            written = (await Cs.PatchAsync(host, entry, changeset, new JsonObject { ["publishedOn"] = "2027-04-01" })).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(entry == wrong ? ["/fields/tags/1"] : [], written["warnings"]!.AsArray().Where(w => (string?)w!["code"] == "fieldInvalid").Select(w => (string?)w!["path"]));
        }
        var refused = (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/tags/1", (string?)Assert.Single(refused["errors"]!.AsArray())!["pointer"]);
        (await Cs.PatchAsync(host, wrong, changeset, new JsonObject { ["tags"] = new JsonArray(tag) })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);

        // An entry of the new type isn't one the field takes, whatever its key was.
        var fresh = await TagAsync(host, "New");
        (await Cs.PatchAsync(host, one, null, new JsonObject { ["tags"] = new JsonArray(fresh) })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
    }

    /// <summary>What such references point to now is read once for a changeset, however many entries hold one.</summary>
    [Fact]
    public async Task References_whose_stored_type_looks_wrong_are_read_once_for_a_changeset()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; what is read is decided in the core, for both storages.");
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var (author, docs) = await Entries.DocsRootAsync(older);
        var changesets = new Dictionary<(int Size, bool Reused), string>();
        foreach (var (size, reused) in new[] { (5, false), (30, false), (5, true), (30, true) })
        {
            var changeset = changesets[(size, reused)] = await Cs.CreateAsync(older);
            for (var i = 0; i < size; i++)
            {
                var tag = await Entries.CreateAndPublishAsync(older, new JsonObject { ["type"] = "tag", ["locale"] = "en", ["fields"] = new JsonObject { ["label"] = "Bikes" } });
                var article = await Entries.CreateAndPublishAsync(older, Entries.Article($"a-{size}-{reused}-{i}".ToLowerInvariant(), "An article", author, docs, extra: new() { ["tags"] = new JsonArray(tag) }));
                (await Cs.PatchAsync(older, article, changeset, new JsonObject { ["publishedOn"] = "2027-04-01" })).Expect(HttpStatusCode.OK);
            }
        }

        EditedModel.Use(m => EditedModel.RenameType(m, "tag", "topic"));
        await using var second = await older.RestartAsync();
        // Before the earlier key is used again every stored type looks right.
        var (few, many) = (await TripsAsync(second, 5, false), await TripsAsync(second, 30, false));
        EditedModel.Use(m =>
        {
            var fresh = SchemaPlanTests.Type(m, "tag").DeepClone();
            EditedModel.RenameType(m, "tag", "topic");
            SchemaPlanTests.Type(m, "topic").Remove("renamedFrom");
            m["types"]!.AsArray().Add(fresh);
        });
        await using var host = await second.RestartAsync();
        // One more each time the publish runs: for its confirm token, and with it.
        Assert.Equal((few + 2, many + 2), (await TripsAsync(host, 5, true), await TripsAsync(host, 30, true)));

        Task<long> TripsAsync(AroniaTestHost on, int size, bool reused) => DerivedDraftRouteTests.RoundTripsAsync(on, async () =>
            (await on.Authoring.PostConfirmed($"changesets/{changesets[(size, reused)]}/publish", new JsonObject())).Expect(HttpStatusCode.OK));
    }

    /// <summary>A long list of values a field doesn't take is one short answer: the first few, and how many more there are.</summary>
    [Fact]
    public async Task Many_such_values_in_a_field_are_the_first_few_and_a_count()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var note = await Entries.CreateAndPublishAsync(older, Note("Many", new() { ["sections"] = new JsonArray([.. Enumerable.Range(0, 60).Select(i => (JsonNode)Hero($"h{i}"))]) }));
        EditedModel.Use(Tightened);
        await using var host = await older.RestartAsync();
        var step = (await AppliedStepsAsync(host)).Single(s => (string?)s!["kind"] == "alterField" && (string?)s["type"] == "note" && (string?)s["field"] == "sections")!;
        Assert.Equal(1, (int)step["affectedCount"]!);

        string[] expected = [.. Enumerable.Range(0, 5).Select(i => $"/fields/sections/{i}/type"), "/fields/sections"];
        var written = (await Cs.PatchAsync(host, note, null, new JsonObject { ["tagline"] = "Again" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(expected, written["warnings"]!.AsArray().Where(w => (string?)w!["code"] == "fieldInvalid").Select(w => (string)w!["path"]!));
        var refused = (await host.Authoring.PostJson($"entries/{note}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal(expected, refused["errors"]!.AsArray().Select(e => (string)e!["pointer"]!));
        Assert.Equal("'sections' has 55 more values it doesn't allow", (string?)refused["errors"]![5]!["message"]);
    }
}
