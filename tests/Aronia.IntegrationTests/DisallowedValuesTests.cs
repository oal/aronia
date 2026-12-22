using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations.Changesets;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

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
        await host.Services.GetRequiredService<ScheduledPublisher>().RunDueAsync(Ct);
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
        static void Before(JsonObject m) => EditedModel.Field(m, "article", "tags")["targets"] = new JsonArray("author", "tag");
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
}
