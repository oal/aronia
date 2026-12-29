using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Manifest;
using Aronia.Cli.Plans;

namespace Aronia.Cli.Tests;

/// <summary>The plan field, key, default, locale and writer rules over the manifest wire shape.</summary>
public sealed class PlanRulesTests
{
    private static SchemaManifest Schema() => new()
    {
        FormatVersion = 1,
        Hash = "sha256:0",
        Sites =
        [
            new ManifestSite { Id = "main", Locales = ["en", "nb"], DefaultLocale = "nb" },
            new ManifestSite { Id = "docs", Locales = ["en"] },
        ],
        Types =
        [
            new ManifestType
            {
                Key = "article",
                Name = "Article",
                Kind = "entry",
                Fields =
                [
                    new ManifestField { Key = "summary", Kind = "text", RenamedFrom = ["oldSummary"] },
                    new ManifestField { Key = "seo", Kind = "object", Object = "Seo", RenamedFrom = ["oldSeo"] },
                    new ManifestField { Key = "rows", Kind = "objects", Object = "Row" },
                    new ManifestField { Key = "section", Kind = "component", Components = ["card"] },
                    new ManifestField { Key = "heading", Kind = "text", Localized = true },
                    new ManifestField { Key = "title", Kind = "text" },
                    new ManifestField { Key = "tags", Kind = "list" },
                    new ManifestField { Key = "body", Kind = "richText" },
                    new ManifestField { Key = "shown", Kind = "boolean", Default = JsonSerializer.SerializeToElement(true) },
                ],
                Computed = [new ManifestField { Key = "oldSummary", Kind = "text" }],
            },
            new ManifestType
            {
                Key = "card",
                Name = "Card",
                Kind = "component",
                Fields = [new ManifestField { Key = "label", Kind = "text", RenamedFrom = ["oldLabel"] }],
            },
        ],
        Objects =
        [
            new ManifestObject
            {
                Name = "Seo",
                Fields =
                [
                    new ManifestField { Key = "title", Kind = "text", RenamedFrom = ["oldTitle"] },
                    new ManifestField { Key = "description", Kind = "text" },
                ],
            },
            new ManifestObject
            {
                Name = "Row",
                Fields =
                [
                    new ManifestField { Key = "label", Kind = "text", RenamedFrom = ["oldLabel"] },
                    new ManifestField { Key = "sub", Kind = "object", Object = "Seo" },
                ],
            },
        ],
    };

    [Fact]
    public void Current_renamed_and_computed_keys_resolve_as_the_host_takes_them()
    {
        var rules = new PlanRules(Schema());
        var article = rules.Type("article")!;
        var computed = rules.Computed(article);

        Assert.Equal("summary", PlanRules.Field(article.Fields, "summary")!.Key);
        Assert.Equal("summary", PlanRules.Field(article.Fields, "oldSummary")!.Key);
        Assert.Null(PlanRules.Field(article.Fields, "oldSummary", computed));
        Assert.Equal("summary", PlanRules.Field(article.Fields, "summary", computed)!.Key);
        Assert.Null(PlanRules.Field(article.Fields, "nothing", computed));
        Assert.Equal("summary", PlanRules.Current(article.Fields, "summary")!.Key);
        Assert.Null(PlanRules.Current(article.Fields, "oldSummary"));
    }

    [Fact]
    public void A_named_lookup_keeps_both_a_current_field_and_another_fields_earlier_key()
    {
        List<ManifestField> fields =
        [
            new ManifestField { Key = "title", Kind = "text" },
            new ManifestField { Key = "heading", Kind = "text", RenamedFrom = ["title"] },
        ];

        Assert.Equal(["title", "heading"], PlanRules.Named(fields, "title").Select(f => f.Key));
    }

    [Fact]
    public void Key_resolution_keeps_the_written_head_and_canonicalizes_nested_paths()
    {
        var rules = new PlanRules(Schema());
        var article = rules.Type("article")!;

        var renamed = rules.ReadKey(article, "oldSeo.oldTitle")!;
        Assert.Equal("seo", renamed.Field.Key);
        Assert.Equal("oldSeo", renamed.Head);
        Assert.Equal(".title", renamed.Path);
        Assert.Equal("oldSeo.title", renamed.WriteKey);
        Assert.Equal("seo.title", renamed.Canonical);

        var keyed = rules.ReadKey(article, "rows[k:r1].sub.oldTitle")!;
        Assert.Equal("rows", keyed.Field.Key);
        Assert.Equal("[k:r1].sub.title", keyed.Path);
        Assert.Equal("rows[k:r1].sub.title", keyed.WriteKey);
        Assert.Equal(3, keyed.Depth);

        var invalid = rules.ReadKey(article, "seo.bad")!;
        Assert.Equal(".bad", invalid.Path);
        Assert.Equal("seo.bad", invalid.Canonical);

        // A computed value's whole key is no field's, but a path named with it still resolves as before.
        Assert.Null(rules.ReadKey(article, "oldSummary"));
        Assert.Equal("summary", rules.ReadKey(article, "oldSummary.x")!.Field.Key);
        Assert.Null(rules.ReadKey(article, "nothing"));
    }

    [Theory]
    [InlineData("seo.oldTitle", ".title")]
    [InlineData("rows[k:r1].oldLabel", "[k:r1].label")]
    [InlineData("rows[k:r1].sub.oldTitle", "[k:r1].sub.title")]
    [InlineData("section.oldLabel", ".oldLabel")]
    public void Paths_canonicalize_objects_and_object_lists_but_not_component_paths(string path, string expectedPath)
    {
        var rules = new PlanRules(Schema());
        var article = rules.Type("article")!;
        var key = rules.ReadKey(article, path)!;

        Assert.Equal(expectedPath, key.Path);
    }

    [Theory]
    [InlineData(".title")]
    [InlineData("[k:a]")]
    [InlineData(".seo[k:a].sub")]
    public void Valid_patch_paths_parse(string path) => Assert.NotNull(PlanRules.ParsePath(path));

    [Theory]
    [InlineData("")]
    [InlineData("title")]
    [InlineData(".1bad")]
    [InlineData(".")]
    [InlineData("[k:]")]
    [InlineData("[x:a]")]
    public void Invalid_patch_paths_are_refused(string path) => Assert.Null(PlanRules.ParsePath(path));

    [Fact]
    public void Reference_walking_resolves_nested_fields_through_objects_and_older_keys()
    {
        var rules = new PlanRules(Schema());
        var article = rules.Type("article")!;

        Assert.Equal(["seo"], rules.FieldsAt(article.Fields, "oldSeo").Select(f => f.Key));
        Assert.Equal(["title"], rules.FieldsAt(article.Fields, "oldSeo.oldTitle").Select(f => f.Key));
        Assert.Equal(["label"], rules.FieldsAt(article.Fields, "rows[k:r1].oldLabel").Select(f => f.Key));
        Assert.Equal(["title"], rules.FieldsAt(article.Fields, "rows[k:r1].sub.oldTitle").Select(f => f.Key));
        Assert.Equal(["label"], rules.FieldsAt(article.Fields, "section.oldLabel").Select(f => f.Key));
        Assert.Empty(rules.FieldsAt(article.Fields, "nothing"));
    }

    [Fact]
    public void Types_objects_and_their_fields_come_from_the_manifest()
    {
        var rules = new PlanRules(Schema());
        var article = rules.Type("article")!;

        Assert.Equal("article", rules.Type("article")!.Key);
        Assert.Null(rules.Type("nothing"));
        Assert.Equal(article.Fields.Count, rules.TypeFields("article")!.Count);
        Assert.Equal("title", rules.ObjectFields("Seo")![0].Key);
        Assert.Equal("Seo", rules.Object("Seo")!.Name);
        Assert.Equal(["oldSummary"], rules.Computed(article)!.Select(k => k).ToArray());
        Assert.Empty(rules.ComputedKeys(rules.Type("card")!));
        Assert.Null(rules.Computed(rules.Type("card")!));
        Assert.Equal(["title", "description"], rules.InnerFields(article.Fields.Single(f => f.Key == "seo")).Select(f => f.Key));
        Assert.Equal(["label", "sub"], rules.InnerFields(article.Fields.Single(f => f.Key == "rows")).Select(f => f.Key));
        Assert.Equal(["label"], rules.InnerFields(article.Fields.Single(f => f.Key == "section")).Select(f => f.Key));
        Assert.Equal("title", rules.ObjectField(article.Fields.Single(f => f.Key == "seo"), "title")!.Key);
        Assert.Null(rules.ObjectField(article.Fields.Single(f => f.Key == "seo"), "oldTitle"));
        Assert.Equal("label", rules.ItemField(article.Fields.Single(f => f.Key == "rows"),
            new JsonObject { ["type"] = "card" }, "label")!.Key);
        Assert.Equal("label", rules.ItemField(article.Fields.Single(f => f.Key == "section"),
            new JsonObject { ["type"] = "card" }, "label")!.Key);
        Assert.Null(rules.ItemField(article.Fields.Single(f => f.Key == "section"),
            new JsonObject { ["type"] = "card" }, "oldLabel"));
        Assert.Null(rules.ItemField(article.Fields.Single(f => f.Key == "section"),
            new JsonObject { ["type"] = "nothing" }, "label"));
        Assert.Equal(["heading"], rules.LocalizedFields(article).Select(f => f.Key));
        Assert.Equal(["heading"], rules.LocalizedKeys(article));
        Assert.Equal(["heading"], rules.LocalizedFields(article, rules.ComputedKeys(article)).Select(f => f.Key));
        Assert.Empty(rules.LocalizedFields(article, new HashSet<string>(StringComparer.Ordinal) { "heading" }));
        Assert.Empty(rules.LocalizedKeys(rules.Type("card")!));
    }

    [Fact]
    public void Caches_follow_type_instances_even_when_their_keys_match()
    {
        var first = new ManifestType
        {
            Key = "same",
            Fields = [new ManifestField { Key = "first", Kind = "text", Localized = true }],
            Computed = [new ManifestField { Key = "one" }],
        };
        var second = new ManifestType
        {
            Key = "same",
            Fields = [new ManifestField { Key = "second", Kind = "text" }],
            Computed = [new ManifestField { Key = "two" }],
        };
        var rules = new PlanRules(new SchemaManifest { Types = [first, second] });

        Assert.Equal("first", rules.ReadKey(first, "first")!.Field.Key);
        Assert.Equal("second", rules.ReadKey(second, "second")!.Field.Key);
        Assert.Null(rules.ReadKey(first, "second"));
        Assert.True(rules.HasLocalized(first));
        Assert.False(rules.HasLocalized(second));
        Assert.Contains("one", rules.ComputedKeys(first));
        Assert.DoesNotContain("one", rules.ComputedKeys(second));
        Assert.Contains("two", rules.ComputedKeys(second));
        Assert.DoesNotContain("two", rules.ComputedKeys(first));
        Assert.IsNotType<HashSet<string>>(rules.ComputedKeys(first));
        Assert.IsNotType<HashSet<string>>(rules.ComputedKeys(second));
    }

    [Fact]
    public void Default_locale_and_field_locale_follow_the_sites_and_field()
    {
        var schema = Schema();
        var rules = new PlanRules(schema);
        var article = rules.Type("article")!;
        var heading = article.Fields.Single(f => f.Key == "heading");
        var title = article.Fields.Single(f => f.Key == "title");

        Assert.Equal("nb", PlanRules.DefaultLocale(schema, "main"));
        Assert.Equal("nb", PlanRules.DefaultLocale(schema, "docs"));
        Assert.Equal("nb", PlanRules.DefaultLocale(schema, "unknown"));
        Assert.Equal("en", PlanRules.DefaultLocale(new SchemaManifest { Sites = [new ManifestSite { Id = "x" }] }, null));

        Assert.Equal("nb", PlanRules.LocaleOf(null, "nb"));
        Assert.Equal("en", PlanRules.LocaleOf("en", "nb"));
        Assert.Equal("nb", rules.Locale(article, heading, null, "nb"));
        Assert.Equal("en", rules.Locale(article, heading, "en", "nb"));
        Assert.Null(rules.Locale(article, title, "en", "nb"));
    }

    [Fact]
    public void Fill_and_empty_values_follow_the_field_kind_and_declared_default()
    {
        var article = new PlanRules(Schema()).Type("article")!;
        var shown = article.Fields.Single(f => f.Key == "shown");
        var tags = article.Fields.Single(f => f.Key == "tags");
        var body = article.Fields.Single(f => f.Key == "body");

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("true"), PlanRules.Fill(shown)));
        Assert.True(JsonNode.DeepEquals(new JsonArray(), PlanRules.Fill(tags)));
        Assert.Null(PlanRules.Fill(body));
        foreach (var kind in new[] { "components", "refs", "objects", "list" })
        {
            Assert.True(JsonNode.DeepEquals(new JsonArray(), PlanRules.Fill(new ManifestField { Kind = kind })));
        }

        foreach (var empty in new[] { null, JsonNode.Parse("false"), JsonNode.Parse("\"\""), new JsonArray(), new JsonObject(), new JsonObject { ["a"] = null } })
        {
            Assert.True(PlanRules.IsEmpty(empty));
        }
        foreach (var filled in new[] { JsonNode.Parse("true"), JsonNode.Parse("0"), JsonNode.Parse("\"x\""), new JsonArray("x"), new JsonObject { ["a"] = 1 } })
        {
            Assert.False(PlanRules.IsEmpty(filled));
        }
    }

    [Fact]
    public void Exact_plain_and_declared_defaults_keep_their_separate_rules()
    {
        var article = new PlanRules(Schema()).Type("article")!;
        var shown = article.Fields.Single(f => f.Key == "shown");
        var tags = article.Fields.Single(f => f.Key == "tags");
        var body = article.Fields.Single(f => f.Key == "body");
        var title = article.Fields.Single(f => f.Key == "title");

        Assert.True(PlanRules.IsExactDefault(new JsonArray(), tags));
        Assert.False(PlanRules.IsExactDefault(null, tags));
        Assert.True(PlanRules.IsExactDefault(null, title));
        Assert.True(PlanRules.IsExactDefault(null, body));
        Assert.True(PlanRules.IsExactDefault(JsonNode.Parse("true"), shown));
        Assert.False(PlanRules.IsExactDefault(JsonNode.Parse("false"), shown));

        Assert.True(PlanRules.IsDefault(tags, null));
        Assert.True(PlanRules.IsDefault(tags, new JsonArray()));
        Assert.True(PlanRules.IsDefault(body, null));
        Assert.False(PlanRules.IsDefault(body, new JsonObject { ["type"] = "doc", ["content"] = new JsonArray() }));
        Assert.True(PlanRules.IsDefault(shown, JsonNode.Parse("true")));
        Assert.False(PlanRules.IsDefault(shown, JsonNode.Parse("false")));

        Assert.True(PlanRules.DefaultEqual(new JsonObject { ["a"] = null }, new JsonObject()));
        Assert.True(PlanRules.DefaultEqual(new JsonObject { ["a"] = 1 }, new JsonObject { ["a"] = 1, ["b"] = null }));
        Assert.False(PlanRules.DefaultEqual(new JsonObject { ["a"] = 1 }, new JsonObject { ["a"] = 2 }));
        Assert.True(PlanRules.DefaultEqual(new JsonArray(1, 2), new JsonArray(1, 2)));
        Assert.False(PlanRules.DefaultEqual(new JsonArray(1), new JsonArray(1, 2)));

        Assert.True(PlanRules.IsDeclaredDefault(shown, JsonNode.Parse("true")));
        Assert.False(PlanRules.IsDeclaredDefault(shown, JsonNode.Parse("false")));
        Assert.True(PlanRules.IsDeclaredDefault(title, null));
        Assert.False(PlanRules.IsDeclaredDefault(tags, new JsonArray()));
        Assert.False(PlanRules.IsDeclaredDefault(null, null));

        var nested = new ManifestField { Key = "config", Kind = "object", Default = JsonDocument.Parse("""{"a":1}""").RootElement.Clone() };
        var withNullPart = JsonNode.Parse("""{"a":1,"b":null}""");
        Assert.True(PlanRules.IsDefault(nested, withNullPart));
        Assert.False(PlanRules.IsDeclaredDefault(nested, withNullPart));
    }

    [Fact]
    public void Writer_entries_skip_directives_and_unknown_keys_in_target_order()
    {
        var rules = new PlanRules(Schema());
        var article = rules.Type("article")!;
        var writer = new PlanRules.Writer(new JsonObject
        {
            ["$asset"] = "@files/a.png",
            ["type"] = "image",
            ["seo.oldTitle"] = "Title",
            ["nothing"] = "Ignored",
            ["title"] = "Article",
        }, null, "asset", Directives: true);

        Assert.Equal(["seo.oldTitle", "title"], rules.Entries(article, writer).Select(p => p.Key.RawKey));

        var typed = new ManifestType
        {
            Key = "typed",
            Fields =
            [
                new ManifestField { Key = "type", Kind = "text" },
                new ManifestField { Key = "label", Kind = "text", RenamedFrom = ["oldLabel"] },
            ],
        };
        var typedRules = new PlanRules(new SchemaManifest { Types = [typed] });
        var directiveWriter = new PlanRules.Writer(new JsonObject
        {
            ["$asset"] = "@files/a.png",
            ["type"] = "image",
            ["oldLabel"] = "Label",
        }, null, "asset", Directives: true);
        Assert.Equal(["label"], typedRules.Entries(typed, directiveWriter).Select(p => p.Key.Field.Key));
        Assert.Equal(["type", "oldLabel"], typedRules.Entries(typed, directiveWriter, skipDirectives: false).Select(p => p.Key.RawKey));
    }

    [Fact]
    public void Writer_entry_at_and_first_whole_key_skip_directives_and_follow_target_order()
    {
        var rules = new PlanRules(Schema());
        var article = rules.Type("article")!;
        var seo = article.Fields.Single(f => f.Key == "seo");
        var writer = new PlanRules.Writer(new JsonObject
        {
            ["$asset"] = "@files/a.png",
            ["type"] = "image",
            ["nothing"] = "Ignored",
            ["seo.title"] = "Path",
            ["oldSeo"] = new JsonObject { ["title"] = "Old" },
        }, null, "asset", Directives: true);

        Assert.Null(rules.EntryAt(article, writer, 0));
        Assert.Null(rules.EntryAt(article, writer, 1));
        Assert.Null(rules.EntryAt(article, writer, 2));
        Assert.Equal("seo.title", rules.EntryAt(article, writer, 3)!.Value.Key.RawKey);
        Assert.Equal("oldSeo", rules.EntryAt(article, writer, 4)!.Value.Key.RawKey);

        var createFields = new JsonObject { ["seo.title"] = "Path", ["oldSeo"] = new JsonObject { ["title"] = "Old" } };
        Assert.Equal("oldSeo", rules.FirstWholeKey(article, createFields.Select(p => p.Key), seo)!.RawKey);

        var localized = new PlanRules.Writer(new JsonObject { ["heading"] = "Hei" }, null, "set");
        Assert.True(rules.WritesField(article, "nb", localized, article.Fields.Single(f => f.Key == "heading"), "nb"));
        Assert.False(rules.WritesField(article, "nb", localized, article.Fields.Single(f => f.Key == "heading"), "en"));
    }

    [Fact]
    public void Writer_writes_order_by_raw_head_group_then_depth_then_target_order()
    {
        var rules = new PlanRules(Schema());
        var article = rules.Type("article")!;
        var seo = article.Fields.Single(f => f.Key == "seo");
        var writer = new PlanRules.Writer(new JsonObject
        {
            ["seo.title"] = "path first",
            ["seo.description"] = "path second",
            ["seo"] = new JsonObject { ["title"] = "whole", ["description"] = "D" },
            ["oldSeo.oldTitle"] = "renamed path",
        }, null, "set:en");

        var writes = rules.Writes(article, "nb", writer, seo, null);

        Assert.Equal(["seo", "seo.title", "seo.description", "oldSeo.oldTitle"], writes.Select(w => w.Key.RawKey));
        Assert.Equal(["seo", "seo.title", "seo.description", "oldSeo.title"], writes.Select(w => w.Key.WriteKey));
        Assert.Equal([0, 1, 1, 1], writes.Select(w => w.Depth));

        var pathsOnly = rules.Writes(article, "nb", writer, seo, null, key => !key.Whole);
        Assert.Equal(["seo.title", "seo.description", "oldSeo.oldTitle"], pathsOnly.Select(w => w.Key.RawKey));
    }

    [Fact]
    public void Writer_queries_follow_field_and_locale_and_find_the_last_whole_write()
    {
        var rules = new PlanRules(Schema());
        var article = rules.Type("article")!;
        var seo = article.Fields.Single(f => f.Key == "seo");
        var heading = article.Fields.Single(f => f.Key == "heading");
        var writer = new PlanRules.Writer(new JsonObject
        {
            ["oldSeo"] = new JsonObject { ["title"] = "Old" },
            ["seo.title"] = "Path",
            ["seo"] = new JsonObject { ["title"] = "New" },
            ["heading"] = "Hei",
        }, "nb", "set:nb");

        Assert.True(rules.WritesField(article, "en", writer, seo, null));
        Assert.True(rules.WritesField(article, "en", writer, heading, "nb"));
        Assert.False(rules.WritesField(article, "en", writer, heading, "en"));
        Assert.False(rules.WritesField(article, "en", new PlanRules.Writer(new JsonObject(), null, "empty"), seo, null));

        var whole = rules.FindWhole(article, "en", writer, seo, null);
        Assert.NotNull(whole);
        var found = whole!.Value;
        Assert.Equal("seo", found.Key.RawKey);
        Assert.Equal("New", (string?)found.Value!["title"]);

        var onlyPath = new PlanRules.Writer(new JsonObject { ["seo.title"] = "Path" }, null, "set");
        Assert.Null(rules.FindWhole(article, "en", onlyPath, seo, null));

        var localizedDefault = new PlanRules.Writer(new JsonObject { ["heading"] = "Hei" }, null, "set");
        Assert.True(rules.WritesField(article, "nb", localizedDefault, heading, "nb"));
        Assert.False(rules.WritesField(article, "nb", localizedDefault, heading, "en"));
    }

    [Fact]
    public void Writer_writes_skip_a_computed_whole_key_but_keep_paths_that_resolve()
    {
        var rules = new PlanRules(Schema());
        var article = rules.Type("article")!;
        var summary = article.Fields.Single(f => f.Key == "summary");
        var whole = new PlanRules.Writer(new JsonObject { ["oldSummary"] = "Computed" }, null, "set");
        var path = new PlanRules.Writer(new JsonObject { ["oldSummary.x"] = "Path" }, null, "set");

        Assert.Empty(rules.Writes(article, "en", whole, summary, null));
        Assert.Single(rules.Writes(article, "en", path, summary, null));
        Assert.False(rules.WritesField(article, "en", whole, summary, null));
        Assert.True(rules.WritesField(article, "en", path, summary, null));
    }

    [Fact]
    public void Common_computed_values_are_the_intersection_of_the_types()
    {
        var rules = new PlanRules(Schema());
        var a = new ManifestType
        {
            Key = "a",
            Computed = [new ManifestField { Key = "one" }, new ManifestField { Key = "two" }],
        };
        var b = new ManifestType
        {
            Key = "b",
            Computed = [new ManifestField { Key = "two" }, new ManifestField { Key = "three" }],
        };

        Assert.Equal(["two"], rules.CommonComputed([a, b])!.Select(f => f.Key));
        Assert.Null(rules.CommonComputed([a, new ManifestType { Key = "c" }]));
        Assert.Null(rules.CommonComputed([]));
    }
}
