using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Entries;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>Input names a field by an earlier key (<c>RenamedFrom</c>): warnings and writes resolve it as the field it is.</summary>
public sealed class RenamedFieldInputTests
{
    private const string Manifest = """
        {
          "formatVersion": 1, "hash": "sha256:renamed",
          "sites": [ { "id": "main", "locales": ["en", "nb"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
          "types": [
            { "key": "article", "name": "Article", "kind": "entry", "localized": true, "titleField": "heading",
              "fields": [
                { "key": "heading", "kind": "text", "required": true, "localized": true, "renamedFrom": ["title"] },
                { "key": "publishedOn", "kind": "date", "required": false, "nullable": true, "localized": false, "renamedFrom": ["published"] },
                { "key": "seo", "kind": "object", "localized": true, "object": "Seo", "default": { "title": null, "noIndex": false }, "renamedFrom": ["oldSeo"] },
                { "key": "sections", "kind": "components", "localized": true, "default": [], "components": ["hero"], "renamedFrom": ["oldSections"] }
              ] },
            { "key": "hero", "name": "Hero", "kind": "component", "standalone": true,
              "fields": [ { "key": "headline", "kind": "text", "required": true, "renamedFrom": ["oldHeadline"] } ] }
          ],
          "objects": [
            { "name": "Seo", "fields": [
              { "key": "title", "kind": "text", "nullable": true, "renamedFrom": ["metaTitle"] },
              { "key": "noIndex", "kind": "boolean", "default": false } ] }
          ]
        }
        """;

    private static readonly ContentSchema Schema = ContentSchema.Parse(Manifest);
    private static readonly ContentTypeSchema Article = Schema.FindType("article")!;

    private static IEnumerable<WriteWarning> InvariantOnly(JsonObject set) =>
        UpdateEntryHandler.InvariantOnly(Article, new UpdateEntry { Entry = new EntryRef(Guid.Parse("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90")), Locale = "nb", Set = set });

    [Fact]
    public void A_localized_field_under_its_earlier_key_is_localized_for_the_locale_warning()
    {
        // The field's earlier key counts as the localized field; with an invariant field beside it too.
        Assert.Empty(InvariantOnly(new JsonObject { ["title"] = "Hei" }));
        Assert.Empty(InvariantOnly(new JsonObject { ["title"] = "Hei", ["publishedOn"] = "2027-01-01" }));
        // Dotted and keyed paths start in the field, so its earlier key works there as the current key does.
        Assert.Empty(InvariantOnly(new JsonObject { ["oldSeo.metaTitle"] = "SEO" }));
        Assert.Empty(InvariantOnly(new JsonObject { ["oldSections[k:a].oldHeadline"] = "Overskrift" }));
        // A locale that names a localized field leaves the warning off even when another name is no field's.
        Assert.Empty(InvariantOnly(new JsonObject { ["title"] = "Hei", ["nope"] = 1 }));
    }

    [Fact]
    public void An_invariant_field_under_its_earlier_key_still_warns_as_the_caller_wrote_it()
    {
        var warning = Assert.Single(InvariantOnly(new JsonObject { ["published"] = "2027-01-01" }));
        Assert.Equal("invariantFields", warning.Code);
        Assert.Contains("'published' is invariant", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("publishedOn", warning.Message, StringComparison.Ordinal);

        // A name no field has is invariant too, named as sent.
        var unknown = Assert.Single(InvariantOnly(new JsonObject { ["nope"] = 1 }));
        Assert.Equal("invariantFields", unknown.Code);
        Assert.Contains("'nope' is invariant", unknown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_whole_object_and_a_dotted_path_write_nested_fields_under_their_current_keys()
    {
        var defaults = Article.CreateDefaults();
        var whole = Drafts.Apply(defaults, Drafts.Prepare(Article, defaults,
            new JsonObject { ["oldSeo"] = new JsonObject { ["metaTitle"] = "Whole", ["noIndex"] = true } }, null, new ValueNormalizer(Schema)));
        Assert.Equal("Whole", (string?)whole.Snapshot["seo"]!["title"]);
        Assert.True((bool)whole.Snapshot["seo"]!["noIndex"]!);
        Assert.False(whole.Snapshot["seo"]!.AsObject().ContainsKey("metaTitle"));

        var dotted = Drafts.Apply(defaults, Drafts.Prepare(Article, defaults,
            new JsonObject { ["oldSeo.metaTitle"] = "Dotted" }, null, new ValueNormalizer(Schema)));
        Assert.Equal("Dotted", (string?)dotted.Snapshot["seo"]!["title"]);
        var change = Assert.Single(dotted.Changes);
        Assert.Equal("seo.title", change.Path);
    }

    [Fact]
    public void A_keyed_path_and_a_list_op_use_a_renamed_field_and_a_renamed_item_field()
    {
        var current = Article.CreateDefaults();
        current["sections"] = new JsonArray(new JsonObject
        {
            ["key"] = "a", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "One" },
        });
        current["sections"]!.AsArray().Add(new JsonObject
        {
            ["key"] = "b", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Two" },
        });

        var ops = FieldOps.Apply(Article, current, null, [new FieldOp("move", "oldSections", Key: "a", After: "b")], null);
        var prepared = Drafts.Prepare(Article, current, ops, null, new ValueNormalizer(Schema));
        var ordered = Drafts.Apply(current, prepared);
        Assert.Equal(["b", "a"], ordered.Snapshot["sections"]!.AsArray().Select(s => (string?)s!["key"]));

        var keyed = Drafts.Apply(current, Drafts.Prepare(Article, current,
            new JsonObject { ["oldSections[k:a].oldHeadline"] = "Changed" }, null, new ValueNormalizer(Schema)));
        Assert.Equal("Changed", (string?)keyed.Snapshot["sections"]![0]!["fields"]!["headline"]);
        var change = Assert.Single(keyed.Changes);
        Assert.Equal("sections[k:a].headline", change.Path);
    }
}
