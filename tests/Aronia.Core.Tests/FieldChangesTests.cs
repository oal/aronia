using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>The differ behind diffs and write results: keyed lists per item, nested fields by path, everything else whole.</summary>
public sealed class FieldChangesTests
{
    private const string Manifest = """
        {
          "formatVersion": 1, "hash": "sha256:changes",
          "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "localePrefix" } ],
          "types": [
            { "key": "page", "name": "Page", "kind": "entry", "titleField": "heading",
              "fields": [
                { "key": "heading", "kind": "text", "required": true },
                { "key": "seo", "kind": "object", "default": { "title": null, "noIndex": false }, "object": "Seo" },
                { "key": "links", "kind": "objects", "default": [], "object": "Link" },
                { "key": "hero", "kind": "component", "nullable": true, "components": ["hero"] },
                { "key": "sections", "kind": "components", "default": [], "components": ["hero", "faq"] }
              ] },
            { "key": "hero", "name": "Hero", "kind": "component", "standalone": true,
              "fields": [ { "key": "headline", "kind": "text", "required": true }, { "key": "seo", "kind": "object", "nullable": true, "object": "Seo" } ] },
            { "key": "faq", "name": "Faq", "kind": "component", "standalone": false,
              "fields": [ { "key": "items", "kind": "components", "default": [], "components": ["faq"] }, { "key": "title", "kind": "text", "nullable": true } ] }
          ],
          "objects": [
            { "name": "Seo", "fields": [ { "key": "title", "kind": "text", "nullable": true }, { "key": "noIndex", "kind": "boolean", "default": false } ] },
            { "name": "Link", "fields": [ { "key": "label", "kind": "text", "nullable": true }, { "key": "url", "kind": "text", "nullable": true } ] }
          ]
        }
        """;

    private static readonly ContentSchema Schema = ContentSchema.Parse(Manifest);
    private static readonly ContentTypeSchema Page = Schema.FindType("page")!;

    private static List<FieldChange> Diff(string before, string after)
    {
        var from = JsonNode.Parse(before)!.AsObject();
        var to = JsonNode.Parse(after)!.AsObject();
        return FieldChanges.Between(Page, from, to, Drafts.ChangedFields(Page, to, from));
    }

    private static string Paths(IEnumerable<FieldChange> changes) => string.Join(" ", changes.Select(c => c.Path));

    [Fact]
    public void A_component_list_is_compared_by_key_with_inserts_removals_changes_and_order()
    {
        var changes = Diff(
            """{ "sections": [ { "key": "a", "type": "hero", "fields": { "headline": "A" } }, { "key": "b", "type": "hero", "fields": { "headline": "B" } }, { "key": "c", "type": "hero", "fields": { "headline": "C" } } ] }""",
            """{ "sections": [ { "key": "c", "type": "hero", "fields": { "headline": "C" } }, { "key": "a", "type": "hero", "fields": { "headline": "A2" } }, { "key": "d", "type": "faq", "fields": { "items": [] } } ] }""");
        Assert.Equal("sections[k:b] sections[k:a].headline sections[k:d] sections#order", Paths(changes));
        Assert.Equal("B", (string?)changes[0].Before!["fields"]!["headline"]);
        Assert.Null(changes[0].After);
        Assert.Equal(("A", "A2"), ((string?)changes[1].Before, (string?)changes[1].After));
        Assert.Null(changes[2].Before);
        Assert.Equal("faq", (string?)changes[2].After!["type"]);
        Assert.Equal("""[{"key":"a","type":"hero"},{"key":"b","type":"hero"},{"key":"c","type":"hero"}]""", changes[3].Before!.ToJsonString());
        Assert.Equal("""[{"key":"c","type":"hero"},{"key":"a","type":"hero"},{"key":"d","type":"faq"}]""", changes[3].After!.ToJsonString());
    }

    [Fact]
    public void Removing_or_appending_at_the_end_has_no_order_change()
    {
        var changes = Diff(
            """{ "sections": [ { "key": "a", "type": "hero", "fields": { "headline": "A" } }, { "key": "b", "type": "hero", "fields": { "headline": "B" } } ] }""",
            """{ "sections": [ { "key": "b", "type": "hero", "fields": { "headline": "B" } }, { "key": "n", "type": "hero", "fields": { "headline": "N" } } ] }""");
        Assert.Equal("sections[k:a] sections[k:n]", Paths(changes));
    }

    [Theory]
    [InlineData("""[ "n", "a", "b" ]""")]
    [InlineData("""[ "a", "n", "b" ]""")]
    [InlineData("""[ "n", "b" ]""")]
    public void Inserting_anywhere_but_the_end_reports_the_order_so_the_place_is_known(string keys)
    {
        static string List(IEnumerable<string> keys) =>
            "[" + string.Join(", ", keys.Select(k => $$"""{ "key": "{{k}}", "type": "hero", "fields": { "headline": "{{k}}" } }""")) + "]";
        var after = JsonNode.Parse(keys)!.AsArray().Select(k => (string)k!).ToList();
        var changes = Diff($$"""{ "sections": {{List(["a", "b"])}} }""", $$"""{ "sections": {{List(after)}} }""");
        var order = Assert.Single(changes, c => c.Path == "sections#order");
        Assert.Equal(after, order.After!.AsArray().Select(i => (string)i!["key"]!));
        Assert.Contains(changes, c => c.Path == "sections[k:n]" && c.Before is null);
        // Appending the same item at the end needs no order: a new item without an order change is at the end.
        Assert.DoesNotContain(Diff($$"""{ "sections": {{List(["a", "b"])}} }""", $$"""{ "sections": {{List(["a", "b", "n"])}} }"""), c => c.Path == "sections#order");
    }

    [Fact]
    public void Nested_components_and_objects_are_followed_by_path()
    {
        var changes = Diff(
            """{ "seo": { "title": "Old", "noIndex": false }, "sections": [ { "key": "f", "type": "faq", "fields": { "title": null, "items": [ { "key": "q1", "type": "faq", "fields": { "title": "Q?", "items": [] } } ] } }, { "key": "h", "type": "hero", "fields": { "headline": "H", "seo": { "title": "x", "noIndex": false } } } ] }""",
            """{ "seo": { "title": "New", "noIndex": true }, "sections": [ { "key": "f", "type": "faq", "fields": { "title": null, "items": [ { "key": "q1", "type": "faq", "fields": { "title": "Q!", "items": [] } } ] } }, { "key": "h", "type": "hero", "fields": { "headline": "H", "seo": { "title": "y", "noIndex": false } } } ] }""");
        Assert.Equal("seo.title seo.noIndex sections[k:f].items[k:q1].title sections[k:h].seo.title", Paths(changes));
        Assert.Equal([null, null, "faq", "hero"], changes.Select(c => c.Component));
    }

    [Fact]
    public void Single_components_and_lists_of_plain_objects_are_compared_inside_too()
    {
        var changes = Diff(
            """{ "hero": { "key": "h", "type": "hero", "fields": { "headline": "A", "seo": null } }, "links": [ { "key": "l1", "fields": { "label": "One", "url": "/1" } }, { "key": "l2", "fields": { "label": "Two", "url": "/2" } } ] }""",
            """{ "hero": { "key": "h", "type": "hero", "fields": { "headline": "B", "seo": null } }, "links": [ { "key": "l2", "fields": { "label": "Two", "url": "/two" } }, { "key": "l1", "fields": { "label": "One", "url": "/1" } } ] }""");
        Assert.Equal("links[k:l2].url links#order hero.headline", Paths(changes));
        Assert.Equal("""[{"key":"l2"},{"key":"l1"}]""", changes[1].After!.ToJsonString());
    }

    [Fact]
    public void What_cannot_be_compared_part_by_part_is_one_whole_change()
    {
        // A changed type is another component; a shared component's fields are its own entry's.
        var retyped = Diff(
            """{ "sections": [ { "key": "a", "type": "hero", "fields": { "headline": "A" } }, { "key": "s", "type": "hero", "ref": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" } ] }""",
            """{ "sections": [ { "key": "a", "type": "faq", "fields": { "items": [] } }, { "key": "s", "type": "hero", "ref": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f91" } ] }""");
        Assert.Equal("sections[k:a] sections[k:s]", Paths(retyped));
        Assert.NotNull(retyped[0].Before);
        Assert.NotNull(retyped[0].After);

        // Items without keys (or sharing one) can't be told apart: the list is whole. So is a scalar.
        Assert.Equal("heading sections", Paths(Diff(
            """{ "heading": "A", "sections": [ { "type": "hero", "fields": { "headline": "A" } } ] }""",
            """{ "heading": "B", "sections": [ { "type": "hero", "fields": { "headline": "B" } } ] }""")));

        // A part never published (no before) reports each field whole.
        var created = FieldChanges.Between(Page, null, JsonNode.Parse("""{ "sections": [ { "key": "a", "type": "hero", "fields": { "headline": "A" } } ] }""")!.AsObject(), ["sections"]);
        Assert.Equal("sections", Paths(created));
        Assert.Null(created[0].Before);
    }
}
