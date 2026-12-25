using System.Text.Json.Nodes;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>
/// The preview hints walk (<see cref="HintMarker"/>): the empty fields of a shaped document that declare a placeholder,
/// in the reader's language, and never a field that was withheld (absent) or the reader may not read.
/// </summary>
public sealed class HintMarkerTests
{
    private static readonly ContentSchema Schema = ContentSchema.Parse("""
        {
          "formatVersion": 1, "hash": "sha256:hints-walk",
          "sites": [{ "id": "main", "locales": ["en", "nb"], "defaultLocale": "en", "urlStrategy": "localePrefix" }],
          "types": [
            { "key": "page", "name": "Page", "kind": "page", "localized": true, "fields": [
              { "key": "heading", "kind": "text", "required": true, "localized": true, "label": "Heading", "placeholder": "Give it a heading" },
              { "key": "summary", "kind": "text", "nullable": true, "localized": true, "placeholder": "Say what it's about" },
              { "key": "formatted", "kind": "text", "format": "email", "nullable": true, "placeholder": "An email" },
              { "key": "slug", "kind": "slug", "nullable": true, "placeholder": "A slug" },
              { "key": "body", "kind": "richText", "localized": true, "components": ["part"], "placeholder": "Write it" },
              { "key": "hero", "kind": "asset", "nullable": true, "targets": ["image"], "placeholder": "Add an image" },
              { "key": "sections", "kind": "components", "components": ["part"], "placeholder": "Add a section" },
              { "key": "only", "kind": "component", "nullable": true, "components": ["part"], "placeholder": "Add the part" },
              { "key": "seo", "kind": "object", "nullable": true, "object": "Seo" },
              { "key": "keywords", "kind": "list", "nullable": true, "item": { "kind": "text" }, "placeholder": "Add keywords" },
              { "key": "editNote", "kind": "text", "nullable": true, "requiresPermission": "Edit", "placeholder": "Notes for editors" },
              { "key": "email", "kind": "text", "nullable": true, "personalData": true, "placeholder": "An email" },
              { "key": "memberNote", "kind": "text", "nullable": true, "visibility": ["members"], "placeholder": "Members only" },
              { "key": "editorNote", "kind": "text", "nullable": true, "visibility": ["nobody"], "placeholder": "Editors only" },
              { "key": "hiddenNote", "kind": "text", "nullable": true, "hidden": true, "placeholder": "Hidden" },
              { "key": "retiredNote", "kind": "text", "nullable": true, "retired": true, "placeholder": "Retired" },
              { "key": "readOnlyNote", "kind": "text", "nullable": true, "readOnly": true, "placeholder": "Read only" },
              { "key": "hiddenBox", "kind": "component", "nullable": true, "components": ["part"], "hidden": true }
            ]},
            { "key": "image", "name": "Image", "kind": "asset", "assetKind": "image", "fields": [] },
            { "key": "part", "name": "Part", "kind": "component", "fields": [
              { "key": "headline", "kind": "text", "nullable": true, "placeholder": "Part headline" },
              { "key": "note", "kind": "richText", "nullable": true, "placeholder": "Part note" }
            ]}
          ],
          "objects": [
            { "name": "Seo", "fields": [
              { "key": "title", "kind": "text", "nullable": true, "placeholder": "As the heading" },
              { "key": "inner", "kind": "object", "nullable": true, "object": "Inner" }
            ]},
            { "name": "Inner", "fields": [
              { "key": "tag", "kind": "text", "nullable": true, "placeholder": "A tag" }
            ]}
          ],
          "labels": { "nb": { "page.heading:placeholder": "Gi den en overskrift", "page.summary:placeholder": "Si hva den handler om" } }
        }
        """);

    private static readonly Guid Entry = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private static string Key(string path) => $"{Entry}:{path}";

    private static JsonObject Page() => new()
    {
        ["heading"] = "",
        ["summary"] = null,
        ["formatted"] = null,
        ["slug"] = null,
        ["body"] = new JsonObject { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray() },
        ["hero"] = null,
        ["sections"] = new JsonArray(),
        ["only"] = null,
        ["seo"] = new JsonObject { ["title"] = "", ["inner"] = new JsonObject { ["tag"] = null } },
        ["keywords"] = new JsonArray(),
        ["editNote"] = null,
        ["email"] = null,
        ["memberNote"] = null,
        ["editorNote"] = null,
        ["hiddenNote"] = null,
        ["retiredNote"] = null,
        ["readOnlyNote"] = null,
        ["hiddenBox"] = null,
    };

    private static JsonObject Hints(JsonObject fields, string? language = null, Reader? reader = null) =>
        HintMarker.Hints(Schema, Schema.FindType("page")!, fields, Entry, reader ?? Reader.Preview, language);

    [Fact]
    public void Reports_the_empty_fields_that_declare_a_placeholder_with_their_kind_and_name()
    {
        var hints = Hints(Page());
        string[] expected = new[] { "heading", "summary", "body", "hero", "sections", "only", "seo.title", "seo.inner.tag", "editNote", "email", "memberNote" }.Select(Key).ToArray();
        Assert.Equal(expected.Order(StringComparer.Ordinal), hints.Select(p => p.Key).Order(StringComparer.Ordinal));
        AssertHint(hints, "heading", "Heading", "Give it a heading", "text");
        AssertHint(hints, "summary", "Summary", "Say what it's about", "text");
        AssertHint(hints, "body", "Body", "Write it", "richText");
        AssertHint(hints, "hero", "Hero", "Add an image", "asset");
        AssertHint(hints, "sections", "Sections", "Add a section", "components");
        AssertHint(hints, "only", "Only", "Add the part", "components");
        AssertHint(hints, "seo.title", "Title", "As the heading", "text");
        AssertHint(hints, "seo.inner.tag", "Tag", "A tag", "text");
        // Write permissions don't filter hints: an empty field a reader may edit only with a permission still hints.
        AssertHint(hints, "editNote", "Edit note", "Notes for editors", "text");
        // Not hints: formatted text, slugs, lists, hidden/retired/read-only fields, no reader's field.
        foreach (var key in new[] { "formatted", "slug", "keywords", "editorNote", "hiddenNote", "retiredNote", "readOnlyNote", "hiddenBox" })
        {
            Assert.False(hints.ContainsKey(Key(key)), key);
        }
    }

    [Fact]
    public void A_reader_not_admitted_to_a_field_gets_no_hint_and_missing_withheld_fields_are_never_empty()
    {
        var fields = Page();
        // Without an admitted reader the members field is withheld (its key absent), and even if a caller left it in, the walk skips it.
        var anonymous = Hints(fields, reader: Reader.Anonymous);
        Assert.False(anonymous.ContainsKey(Key("memberNote")));
        Assert.Contains(Key("heading"), anonymous.Select(p => p.Key));
        // A value withheld from the reader is absent, never reported as empty: top level and nested.
        var withheld = Page();
        withheld.Remove("heading");
        withheld.Remove("editNote");
        withheld.Remove("email");
        withheld["seo"]!.AsObject().Remove("title");
        withheld["seo"]!["inner"]!.AsObject().Remove("tag");
        // A field only the applied model knows isn't in the stored fields either; one written there is not this model's field.
        withheld["futureField"] = null;
        withheld["seo"]!["futureNested"] = null;
        var hints = Hints(withheld);
        foreach (var key in new[] { "heading", "editNote", "email", "seo.title", "seo.inner.tag", "futureField", "seo.futureNested" })
        {
            Assert.False(hints.ContainsKey(Key(key)), key);
        }
        Assert.True(hints.ContainsKey(Key("summary")));
    }

    [Fact]
    public void Walks_nested_objects_components_rich_text_components_and_shared_components()
    {
        var fields = Page();
        fields["heading"] = "Not empty";
        fields["summary"] = " ";
        var embedded = new JsonObject
        {
            ["key"] = "q",
            ["componentType"] = "part",
            ["fields"] = new JsonObject
            {
                ["headline"] = null,
                ["note"] = new JsonObject { ["type"] = "doc", ["content"] = new JsonArray() },
            },
        };
        fields["body"] = new JsonObject
        {
            ["type"] = "doc",
            ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Text" }) },
                new JsonObject { ["type"] = "component", ["attrs"] = embedded }),
        };
        fields["sections"] = new JsonArray(
            new JsonObject { ["key"] = "a", ["type"] = "part", ["sys"] = new JsonObject { ["ref"] = null }, ["fields"] = new JsonObject { ["headline"] = "", ["note"] = null } },
            new JsonObject { ["key"] = "s", ["type"] = "part", ["sys"] = new JsonObject { ["ref"] = "5d0c7a10-aaaa-4bbb-8ccc-0123456789ab", ["locale"] = "en" }, ["fields"] = new JsonObject { ["headline"] = null } });
        var hints = Hints(fields);
        Assert.False(hints.ContainsKey(Key("sections")));
        Assert.False(hints.ContainsKey(Key("body")));
        // Whitespace is a value; filled headings aren't empty.
        Assert.False(hints.ContainsKey(Key("heading")));
        Assert.False(hints.ContainsKey(Key("summary")));
        var shared = Guid.Parse("5d0c7a10-aaaa-4bbb-8ccc-0123456789ab");
        foreach (var key in new[] { "body[k:q].headline", "body[k:q].note", "sections[k:a].headline", "sections[k:a].note" })
        {
            Assert.True(hints.ContainsKey(Key(key)), key);
        }
        Assert.True(hints.ContainsKey($"{shared}:headline"));
        AssertHint(hints, "sections[k:a].headline", "Headline", "Part headline", "text");
        AssertHint(hints, "body[k:q].note", "Note", "Part note", "richText");
    }

    [Fact]
    public void Uses_the_readers_language_and_falls_back_per_key()
    {
        var nb = Hints(Page(), "nb");
        AssertHint(nb, "heading", "Heading", "Gi den en overskrift", "text");
        AssertHint(nb, "summary", "Summary", "Si hva den handler om", "text");
        var en = Hints(Page(), "en");
        AssertHint(en, "heading", "Heading", "Give it a heading", "text");
    }

    [Fact]
    public void A_field_selected_only_as_a_computed_values_input_is_not_hinted()
    {
        var fields = Page();
        var computed = new Selection(false, false, new Dictionary<string, FieldSelection>(StringComparer.Ordinal)
        {
            ["words"] = new FieldSelection(null, null, []),
            ["heading"] = new FieldSelection(null, null, []) { ComputedInput = true },
        }, new Dictionary<string, Selection>(StringComparer.Ordinal));
        var hints = HintMarker.Hints(Schema, Schema.FindType("page")!, fields, Entry, Reader.Preview, null, selection: computed);
        Assert.Empty(hints);
        var returned = new Selection(false, false, new Dictionary<string, FieldSelection>(StringComparer.Ordinal)
        {
            ["heading"] = new FieldSelection(null, null, []),
        }, new Dictionary<string, Selection>(StringComparer.Ordinal));
        var one = HintMarker.Hints(Schema, Schema.FindType("page")!, fields, Entry, Reader.Preview, null, selection: returned);
        Assert.Equal([Key("heading")], one.Select(p => p.Key).ToArray());
    }

    private static void AssertHint(JsonObject hints, string path, string label, string placeholder, string kind)
    {
        var hint = hints[Key(path)]?.AsObject() ?? throw new Xunit.Sdk.XunitException($"No hint for {path}: {hints.ToJsonString()}");
        Assert.Equal((label, placeholder, kind), ((string?)hint["label"], (string?)hint["placeholder"], (string?)hint["kind"]));
    }
}
