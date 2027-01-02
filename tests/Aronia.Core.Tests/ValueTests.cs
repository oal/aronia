using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>The structured kinds: references, links, components with keys and plain objects, apart from storage.</summary>
public sealed class ValueTests
{
    private const string Manifest = """
        {
          "formatVersion": 1, "hash": "sha256:values",
          "sites": [ { "id": "main", "locales": ["en", "nb"], "defaultLocale": "en", "urlStrategy": "localePrefix" } ],
          "types": [
            { "key": "page", "name": "Page", "kind": "page", "localized": true, "titleField": "heading",
              "route": { "tokens": ["parent", "slug"], "tree": true },
              "fields": [
                { "key": "slug", "kind": "slug", "required": true, "localized": true, "builtIn": true },
                { "key": "heading", "kind": "text", "required": true, "localized": true },
                { "key": "author", "kind": "ref", "required": true, "targets": ["author"] },
                { "key": "tags", "kind": "refs", "default": [], "constraints": { "maxItems": 2 }, "targets": ["author"] },
                { "key": "cta", "kind": "link", "nullable": true, "localized": true },
                { "key": "seo", "kind": "object", "localized": true, "default": { "title": null, "noIndex": false }, "object": "Seo" },
                { "key": "sections", "kind": "components", "localized": true, "default": [], "components": ["hero", "faq"] },
                { "key": "content", "kind": "richText", "localized": true, "default": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [] }, "components": ["callout", "hero"] }
              ] },
            { "key": "author", "name": "Author", "kind": "entry", "titleField": "name",
              "fields": [ { "key": "name", "kind": "text", "required": true } ] },
            { "key": "hero", "name": "Hero", "kind": "component", "standalone": true,
              "fields": [ { "key": "headline", "kind": "text", "required": true }, { "key": "image", "kind": "ref", "nullable": true, "targets": ["author"] } ] },
            { "key": "callout", "name": "Callout", "kind": "component", "standalone": false,
              "fields": [ { "key": "tone", "kind": "text", "required": true }, { "key": "count", "kind": "number", "format": "int32", "default": 0 },
                          { "key": "text", "kind": "richText", "default": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [] } } ] },
            { "key": "faq", "name": "Faq", "kind": "component", "standalone": false,
              "fields": [ { "key": "items", "kind": "components", "default": [], "components": ["faq"] } ] }
          ],
          "objects": [
            { "name": "Seo", "fields": [
              { "key": "title", "kind": "text", "nullable": true, "constraints": { "maxLength": 5 } },
              { "key": "noIndex", "kind": "boolean", "default": false } ] }
          ]
        }
        """;

    private static readonly ContentSchema Schema = ContentSchema.Parse(Manifest);
    private static readonly ContentTypeSchema Page = Schema.FindType("page")!;
    private static readonly string Id = Guid.CreateVersion7().ToString();

    private static (JsonNode? Value, ValueNormalizer Normalizer) Normalize(string field, string json)
    {
        var normalizer = new ValueNormalizer(Schema);
        return (normalizer.Normalize(Page.FindField(field)!, JsonNode.Parse(json), "/fields/" + field), normalizer);
    }

    [Fact]
    public void A_markdown_directive_is_a_component_whose_body_goes_into_its_first_rich_text_field()
    {
        static string Md(string markdown) => new JsonObject { ["$markdown"] = markdown }.ToJsonString();
        var (content, normalizer) = Normalize("content", Md(":::callout{#tip1 tone=tip count=2}\nSee **this**.\n:::\n\n:::hero{headline=Big}\n:::"));
        var callout = content!["content"]![0]!["attrs"]!.AsObject();
        Assert.Equal("tip1", (string?)callout["key"]);
        Assert.Equal("callout", (string?)callout["componentType"]);
        Assert.Equal("tip", (string?)callout["fields"]!["tone"]);
        Assert.Equal(2, (int)callout["fields"]!["count"]!);
        Assert.Equal("this", (string?)callout["fields"]!["text"]!["content"]![0]!["content"]![1]!["text"]);
        Assert.False(callout.ContainsKey("body"));
        Assert.Equal("Big", (string?)content["content"]![1]!["attrs"]!["fields"]!["headline"]);
        Assert.Empty(normalizer.Notes);

        // A body needs a rich-text field to go into, and the directive mustn't set that field as well.
        var noField = Assert.Throws<ProblemException>(() => Normalize("content", Md(":::hero{headline=Big}\nText\n:::")));
        Assert.Equal("/fields/content/content/0/attrs/body", noField.Problem.Errors[0].Pointer);
        var both = Assert.Throws<ProblemException>(() => Normalize("content", Md(":::callout{tone=tip text=x}\nBody\n:::")));
        Assert.Contains("'text'", both.Problem.Errors[0].Message, StringComparison.Ordinal);
        // A type the field doesn't allow is refused like any component; a directive inside a list stays text, with a warning.
        Assert.Throws<ProblemException>(() => Normalize("content", Md(":::faq\n:::")));
        var (_, nested) = Normalize("content", Md("- :::callout{tone=tip}\n  text"));
        Assert.Contains(nested.Notes, w => w.Code == "markdownUnsupported" && w.Message.Contains("directive, at line 1, column 3", StringComparison.Ordinal));
    }

    [Fact]
    public void Html_in_a_list_only_rich_text_field_is_refused_with_a_typed_problem_not_a_crash()
    {
        const string manifest = """
            {
              "formatVersion": 1, "hash": "sha256:listonly",
              "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "localePrefix" } ],
              "types": [
                { "key": "page", "name": "Page", "kind": "page", "localized": false, "titleField": "heading",
                  "route": { "tokens": ["parent", "slug"], "tree": true },
                  "fields": [
                    { "key": "slug", "kind": "slug", "required": true, "builtIn": true },
                    { "key": "heading", "kind": "text", "required": true },
                    { "key": "body", "kind": "richText", "allow": { "nodes": ["bulletList"], "marks": [] } }
                  ] }
              ]
            }
            """;
        var schema = ContentSchema.Parse(manifest);
        var page = schema.FindType("page")!;
        var normalizer = new ValueNormalizer(schema);
        var ex = Assert.Throws<ProblemException>(() => normalizer.Normalize(page.FindField("body")!, new JsonObject { ["$html"] = "<ul><li>text</li></ul>" }, "/fields/body"));
        Assert.Equal("fieldInvalid", ex.Problem.Reason);
        Assert.Contains("body", ex.Problem.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Html_issues_after_the_limit_are_counted_and_lost_content_is_not_crowded_out()
    {
        var attrs = string.Concat(Enumerable.Range(0, 105).Select(i => $"on{i}=\"x\" "));
        var (content, normalizer) = Normalize("content", new JsonObject { ["$html"] = $"<p {attrs}>text <img src=\"x\"></p>" }.ToJsonString());
        Assert.Equal("text", (string?)content!["content"]![0]!["content"]![0]!["text"]);
        Assert.Contains(normalizer.Notes, w => w.Code == "htmlUnsupported" && w.Message.Contains("image img", StringComparison.Ordinal));
        Assert.Contains(normalizer.Notes, w => w.Code == "htmlUnsupported" && w.Message.Contains("more HTML construct", StringComparison.Ordinal));
    }

    [Fact]
    public void Html_in_a_rich_text_field_converts_and_notes_what_it_dropped()
    {
        var (content, normalizer) = Normalize("content", """{ "$html": "<h2>Title</h2><p onclick=\"x\">Hi <span>there</span> <img src=\"x.png\" alt=\"Pic\"></p>" }""");
        Assert.Equal("heading", (string?)content!["content"]![0]!["type"]);
        Assert.Equal("paragraph", (string?)content["content"]![1]!["type"]);
        Assert.Equal("Hi there", (string?)content["content"]![1]!["content"]![0]!["text"]);
        Assert.Contains(normalizer.Notes, w => w.Code == "htmlUnsupported" && w.Message.Contains("attribute onclick", StringComparison.Ordinal));
        Assert.Contains(normalizer.Notes, w => w.Code == "htmlUnsupported" && w.Message.Contains("element span", StringComparison.Ordinal));
        Assert.Contains(normalizer.Notes, w => w.Code == "htmlUnsupported" && w.Message.Contains("image img", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\"{0}\"")]
    [InlineData("{{ \"id\": \"{0}\" }}")]
    [InlineData("{{ \"id\": \"{0}\", \"type\": \"author\", \"sys\": {{ \"title\": \"Kari\", \"url\": null }} }}")]
    public void References_are_stored_as_id_and_type_whatever_form_they_come_in(string form)
    {
        var (value, normalizer) = Normalize("author", string.Format(System.Globalization.CultureInfo.InvariantCulture, form, Id));
        Assert.Equal(Id, (string?)value!["id"]);
        Assert.False(value.AsObject().ContainsKey("sys"));
        var pending = Assert.Single(normalizer.References);
        Assert.Equal("/fields/author", pending.Pointer);
        Assert.Equal(["author"], pending.AllowedTypes);
    }

    [Fact]
    public void Links_drop_their_resolved_url_and_refuse_unsafe_schemes()
    {
        var (link, normalizer) = Normalize("cta", $$"""{ "kind": "internal", "ref": { "id": "{{Id}}", "sys": { "url": "/x" } }, "anchor": "#top", "url": "/x#top" }""");
        Assert.Equal("top", (string?)link!["anchor"]);
        Assert.Null(link["query"]);
        Assert.False(link.AsObject().ContainsKey("url"));
        Assert.Equal("/fields/cta/ref", Assert.Single(normalizer.References).Pointer);

        var external = Normalize("cta", """{ "kind": "external", "href": "https://example.com", "url": "https://example.com" }""").Value!;
        Assert.Equal("""{"kind":"external","href":"https://example.com"}""", external.ToJsonString());
        var mark = Stega.Encode("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90:en:title");
        Assert.Equal("""{"kind":"external","href":"https://example.com"}""",
            Normalize("cta", new System.Text.Json.Nodes.JsonObject { ["kind"] = "external", ["href"] = "https://example.com" + mark }.ToJsonString()).Value!.ToJsonString());
        var unsafeLink = Assert.Throws<ProblemException>(() => Normalize("cta", """{ "kind": "external", "href": "javascript:alert(1)" }"""));
        Assert.Equal("/fields/cta/href", unsafeLink.Problem.Errors[0].Pointer);
    }

    [Fact]
    public void Components_are_completed_with_defaults_and_shared_ones_keep_only_their_reference()
    {
        var (sections, normalizer) = Normalize("sections", $$"""
            [ { "type": "hero", "fields": { "headline": "Hi" } },
              { "key": "k2", "type": "hero", "sys": { "ref": "{{Id}}" }, "fields": { "headline": "ignored" } } ]
            """);
        var embedded = sections![0]!;
        Assert.Null(embedded["key"]);
        Assert.Equal("""{"headline":"Hi","image":null}""", embedded["fields"]!.ToJsonString());
        Assert.Equal($$"""{"key":"k2","type":"hero","ref":"{{Id}}"}""", sections[1]!.ToJsonString());
        Assert.Contains(normalizer.References, r => r.Kind == ReferenceKind.Component && r.Pointer == "/fields/sections/1/sys/ref");
    }

    [Fact]
    public void Components_can_nest_four_levels_deep_and_no_deeper()
    {
        string Nest(int depth) => depth == 0 ? "[]" : $$"""[ { "type": "faq", "fields": { "items": {{Nest(depth - 1)}} } } ]""";
        Normalize("sections", Nest(4));
        var tooDeep = Assert.Throws<ProblemException>(() => Normalize("sections", Nest(5)));
        Assert.Contains("more than 4 levels", tooDeep.Problem.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_standalone_component_types_can_be_shared()
    {
        var e = Assert.Throws<ProblemException>(() => Normalize("sections", $$"""[ { "type": "faq", "ref": "{{Id}}" } ]"""));
        Assert.Equal("/fields/sections/0/sys/ref", e.Problem.Errors[0].Pointer);
    }

    [Fact]
    public void Missing_keys_are_generated_without_reusing_taken_ones_and_duplicates_are_refused()
    {
        var current = Page.CreateDefaults();
        var normalizer = new ValueNormalizer(Schema);
        var prepared = Drafts.Prepare(Page, current, new JsonObject
        {
            ["sections"] = JsonNode.Parse("""[ { "key": "a1", "type": "faq", "fields": { "items": [ { "type": "faq" } ] } }, { "type": "hero", "fields": { "headline": "x" } } ]"""),
        }, null, normalizer);
        var outcome = Drafts.Apply(current, prepared);
        var keys = ComponentKeys.Collect(Schema, Page, outcome.Snapshot);
        Assert.True(keys.Count == 3, outcome.Snapshot.ToJsonString());
        Assert.Contains("a1", keys);
        ComponentKeys.CheckUnique(Schema, Page, outcome.Snapshot);

        var duplicate = Page.CreateDefaults();
        duplicate["sections"] = JsonNode.Parse("""[ { "key": "a1", "type": "hero", "fields": { "headline": "x" } }, { "key": "a1", "type": "hero", "fields": { "headline": "y" } } ]""");
        var e = Assert.Throws<ProblemException>(() => ComponentKeys.CheckUnique(Schema, Page, duplicate));
        Assert.Equal("/fields/sections/1/key", e.Problem.Errors[0].Pointer);
    }

    [Fact]
    public void Patch_paths_address_object_fields_and_component_fields_by_key()
    {
        var current = Page.CreateDefaults();
        current["sections"] = JsonNode.Parse("""[ { "key": "a1", "type": "hero", "fields": { "headline": "One", "image": null } }, { "key": "b2", "type": "hero", "fields": { "headline": "Two", "image": null } } ]""");
        var prepared = Drafts.Prepare(Page, current, new JsonObject { ["sections[k:b2].headline"] = "Deux", ["seo.title"] = "SEO" }, null, new ValueNormalizer(Schema));
        var outcome = Drafts.Apply(current, prepared);

        Assert.Equal(["sections[k:b2].headline", "seo.title"], outcome.Changes.Select(c => c.Path));
        Assert.Equal(["sections", "seo"], outcome.ChangedFields);
        Assert.Equal("Deux", (string?)outcome.Snapshot["sections"]![1]!["fields"]!["headline"]);
        Assert.Equal("One", (string?)outcome.Snapshot["sections"]![0]!["fields"]!["headline"]);

        // Replacing a component by its path keeps its key.
        var replaced = Drafts.Apply(current, Drafts.Prepare(Page, current, new JsonObject { ["sections[k:a1]"] = JsonNode.Parse("""{ "type": "hero", "fields": { "headline": "New" } }""") }, null, new ValueNormalizer(Schema)));
        Assert.Equal("a1", (string?)replaced.Snapshot["sections"]![0]!["key"]);
    }

    [Fact]
    public void Component_keys_are_collected_and_checked_as_the_walker_finds_the_components()
    {
        var random = new Random(507);
        for (var round = 0; round < 500; round++)
        {
            var values = Page.CreateDefaults();
            values["sections"] = Sections(random, 0);
            var walked = ValueWalker.Components(Schema, Page, values).ToList();
            var keys = walked.Select(c => c.Key).OfType<string>().ToList();
            Assert.True(ComponentKeys.Collect(Schema, Page, values).SetEquals(keys), values.ToJsonString());

            var seen = new HashSet<string>();
            if (walked.FirstOrDefault(c => c.Key is { } key && !seen.Add(key)) is { } second)
            {
                var e = Assert.Throws<ProblemException>(() => ComponentKeys.CheckUnique(Schema, Page, values));
                Assert.Equal(second.Pointer + "/key", e.Problem.Errors[0].Pointer);
            }
            else
            {
                ComponentKeys.CheckUnique(Schema, Page, values);
            }
        }

        static JsonArray Sections(Random random, int depth)
        {
            var list = new JsonArray();
            for (var i = random.Next(0, 4); i > 0; i--)
            {
                var item = new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "x" } };
                if (depth < 3 && random.Next(2) == 0)
                {
                    item = new JsonObject { ["type"] = "faq", ["fields"] = new JsonObject { ["items"] = Sections(random, depth + 1) } };
                }
                if (random.Next(4) > 0)
                {
                    item["key"] = "k" + random.Next(30);
                }
                list.Add((JsonNode)item);
            }
            return list;
        }
    }

    [Fact]
    public void The_value_walk_visits_the_same_fields_and_holders_as_the_site_walk()
    {
        var values = Page.CreateDefaults();
        values["author"] = new JsonObject { ["id"] = Id, ["type"] = "author" };
        values["seo"] = JsonNode.Parse("""{ "title": "T", "noIndex": false }""");
        values["sections"] = JsonNode.Parse($$"""[ { "key": "a1", "type": "hero", "fields": { "headline": "x", "image": { "id": "{{Id}}" } } }, { "key": "s1", "type": "faq", "fields": { "items": [ { "type": "faq", "fields": { "items": [] } } ] } } ]""");
        values["content"] = JsonNode.Parse("""{ "type": "doc", "content": [ { "type": "component", "attrs": { "componentType": "callout", "fields": { "tone": "tip", "count": 1, "text": { "type": "doc", "content": [] } } } } ] }""");
        var sites = ValueWalker.Fields(Schema, Page, values).Select(s => (Key: s.Field.Key, s.Parent)).ToList();
        var walked = ValueWalker.Values(Schema, Page, values).ToList();
        Assert.Equal(sites.Count, walked.Count);
        for (var i = 0; i < sites.Count; i++)
        {
            Assert.Equal(sites[i].Key, walked[i].Field.Key);
            Assert.Same(sites[i].Parent, walked[i].Parent);
        }
    }

    [Fact]
    public void What_a_read_expands_is_listed_in_the_value_walks_order_without_what_is_empty()
    {
        var values = Page.CreateDefaults();
        values["author"] = new JsonObject { ["id"] = Id, ["type"] = "author" };
        values["sections"] = JsonNode.Parse($$"""[ { "key": "a1", "type": "hero", "fields": { "headline": "x", "image": { "id": "{{Id}}" } } }, { "key": "s1", "type": "faq", "fields": { "items": [ { "type": "faq", "fields": { "items": [] } } ] } } ]""");
        var text = JsonNode.Parse($$"""
            { "type": "doc", "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "x", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{Id}}" } } } ] } ] },
              { "type": "component", "attrs": { "componentType": "callout", "fields": { "tone": "tip", "text": { "type": "doc", "content": [] } } } } ] }
            """)!.AsObject();
        values["content"] = text;

        bool Holds(FieldSchema field, JsonObject parent) => (field.Kind, parent[field.Key]) switch
        {
            (FieldKind.Ref or FieldKind.Asset or FieldKind.Refs or FieldKind.Link or FieldKind.Component, not null) => true,
            (FieldKind.Components, JsonArray items) => items.Count > 0,
            (FieldKind.RichText, JsonObject doc) => doc == text,
            _ => false,
        };
        var expected = ValueWalker.Values(Schema, Page, values).Where(v => Holds(v.Field, v.Parent)).ToList();
        var found = ValueWalker.Expandable(Schema, Page, values);
        Assert.Contains(found, f => f.Text is { Links.Count: 1, Components.Count: 1 });
        Assert.Equal(expected.Select(v => v.Field.Key), found.Select(f => f.Field.Key));
        Assert.Equal(expected.Select(v => v.Parent), found.Select(f => f.Parent), ReferenceEqualityComparer.Instance);
        // Rich text that is known to hold nothing isn't looked into, nor the components in it.
        var known = new RichTextBlocks();
        known.AddPlain(text);
        Assert.DoesNotContain(ValueWalker.Expandable(Schema, Page, values, known), f => f.Field.Kind == FieldKind.RichText);
    }

    [Fact]
    public void References_are_found_with_their_paths_and_whether_they_are_required()
    {
        var values = Page.CreateDefaults();
        values["author"] = new JsonObject { ["id"] = Id, ["type"] = "author" };
        values["sections"] = JsonNode.Parse($$"""[ { "key": "a1", "type": "hero", "fields": { "headline": "x", "image": { "id": "{{Id}}" } } }, { "key": "s1", "type": "hero", "ref": "{{Id}}" } ]""");
        var found = ValueWalker.References(Schema, Page, values).Select(r => (r.Path, r.Kind, r.Required)).ToList();
        Assert.Equal([("author", ReferenceKind.Ref, true), ("sections[k:a1].image", ReferenceKind.Ref, false), ("sections[k:s1]", ReferenceKind.Component, true)], found);
    }

    [Fact]
    public void Publish_checks_reach_into_objects_components_and_lists()
    {
        var values = Page.CreateDefaults();
        values["seo"] = JsonNode.Parse("""{ "title": "Too long", "noIndex": false }""");
        values["tags"] = new JsonArray(new JsonObject { ["id"] = Id }, new JsonObject { ["id"] = Id }, new JsonObject { ["id"] = Id });
        values["sections"] = JsonNode.Parse("""[ { "key": "a1", "type": "hero", "fields": { "headline": "", "image": null } } ]""");
        var issues = FieldValues.Check(Page, values, Schema).Select(i => (i.Path, i.Code)).ToList();
        Assert.Contains(("/fields/seo/title", "fieldInvalid"), issues);
        Assert.Contains(("/fields/tags", "fieldInvalid"), issues);
        Assert.Contains(("/fields/sections/0/fields/headline", "requiredMissing"), issues);
        Assert.Contains(("/fields/author", "requiredMissing"), issues);
    }

    /// <summary>A stored value the field doesn't take is refused where a write of the same value is, with the same words (#304).</summary>
    [Fact]
    public void Publish_checks_refuse_what_a_write_would_refuse()
    {
        var values = Page.CreateDefaults();
        values["author"] = new JsonObject { ["id"] = Id, ["type"] = "page" };
        values["tags"] = new JsonArray(new JsonObject { ["id"] = Id }, new JsonObject { ["id"] = Id, ["type"] = "page" });
        values["sections"] = JsonNode.Parse("""[ { "key": "a1", "type": "hero", "fields": { "headline": "x", "image": null } }, { "key": "b2", "type": "gone", "fields": {} }, { "key": "c3", "type": "gone", "ref": "0197b0a0-0000-7000-8000-000000000001" } ]""");
        var issues = FieldValues.Check(Page, values, Schema).Where(i => i.Code != "requiredMissing").ToDictionary(i => i.Path, i => i.Message);

        Assert.Equal(["/fields/author", "/fields/sections/1/type", "/fields/sections/2/type", "/fields/tags/1"], issues.Keys.Order(StringComparer.Ordinal));
        Assert.Equal($"'author' must point to a 'author'; '{Id}' is a 'page'", issues["/fields/author"]);
        var written = Assert.Throws<ProblemException>(() => new ValueNormalizer(Schema).Normalize(Page.FindField("sections")!, values["sections"], "/fields/sections"));
        Assert.Equal(("/fields/sections/1/type", issues["/fields/sections/1/type"]), (written.Problem.Errors[0].Pointer, written.Problem.Errors[0].Message));
    }

    /// <summary>A reference stored under a type its field doesn't allow is judged by what its target is now; one whose stored type is fine isn't asked about.</summary>
    [Fact]
    public void A_references_target_decides_when_its_stored_type_looks_wrong()
    {
        var (right, wrong, gone, fine) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var values = Page.CreateDefaults();
        values["tags"] = new JsonArray([.. new[] { (right, "page"), (wrong, "page"), (gone, "page"), (fine, "author") }
            .Select(r => (JsonNode)new JsonObject { ["id"] = r.Item1.ToString(), ["type"] = r.Item2 })]);

        Assert.Equal([right, wrong, gone], FieldValues.DoubtfulTargets(Schema, Page, values));
        var types = new Dictionary<Guid, string> { [right] = "author", [wrong] = "tag" };
        var issue = Assert.Single(FieldValues.Check(Page, values, Schema, targetType: types.GetValueOrDefault), i => i.Path.StartsWith("/fields/tags/", StringComparison.Ordinal));
        Assert.Equal(("/fields/tags/1", $"'tags' must point to a 'author'; '{wrong}' is a 'tag'"), (issue.Path, issue.Message));
    }

    [Fact]
    public void A_type_with_localized_fields_splits_them_into_its_variant()
    {
        Assert.True(Page.HasVariants);
        Assert.Equal(["author", "tags"], Page.Invariant.Fields.Select(f => f.Key));
        Assert.Equal(["slug", "heading", "cta", "seo", "sections", "content"], Page.Variant.Fields.Select(f => f.Key));
        Assert.False(Schema.FindType("author")!.HasVariants);
        var site = Schema.FindSite("main")!;
        Assert.Equal(["nb", "en"], site.FallbackChain("nb"));
        Assert.Equal(["en"], site.FallbackChain("en"));
    }

    [Fact]
    public void A_reading_chain_follows_every_fallback_once_in_first_seen_order()
    {
        var schema = ContentSchema.Parse("""
            {
              "formatVersion": 1, "hash": "sha256:chains",
              "sites": [
                { "id": "chains", "locales": ["en", "nb", "nn", "de"], "defaultLocale": "en", "urlStrategy": "localePrefix",
                  "fallbacks": { "nn": ["nb"], "nb": ["en"], "de": ["nn", "en"] } },
                { "id": "cycle", "locales": ["en", "nb", "nn"], "defaultLocale": "en", "urlStrategy": "localePrefix",
                  "fallbacks": { "nn": ["nb"], "nb": ["nn", "en"] } }
              ],
              "types": []
            }
            """);
        var chains = schema.FindSite("chains")!;
        Assert.Equal(["nn", "nb", "en"], schema.ReadingChain(chains, "nn"));
        Assert.Equal(["nb", "en"], schema.ReadingChain(chains, "nb"));
        Assert.Equal(["de", "nn", "en", "nb"], schema.ReadingChain(chains, "de"));
        Assert.Equal(["en"], schema.ReadingChain(chains, "en"));
        var cycle = schema.FindSite("cycle")!;
        Assert.Equal(["nn", "nb", "en"], schema.ReadingChain(cycle, "nn"));
        Assert.Equal(["nb", "nn", "en"], schema.ReadingChain(cycle, "nb"));
        Assert.Equal(["nb", "en"], schema.ReadingChain("chains", "nb"));
        Assert.Equal(["nb", "en"], schema.ReadingChain((string?)null, "nb"));
    }
}
