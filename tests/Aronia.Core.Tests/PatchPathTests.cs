using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>
/// Patch paths against the paths diffs report: every path a diff names can be set back (items of plain-object lists
/// included), and sets compose with list ops on the list around them.
/// </summary>
public sealed class PatchPathTests
{
    private const string Manifest = """
        {
          "formatVersion": 1, "hash": "sha256:paths",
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

    private const string Before = """
        {
          "heading": "H",
          "seo": { "title": "Old", "noIndex": false },
          "links": [ { "key": "l1", "fields": { "label": "One", "url": "/1" } }, { "key": "l2", "fields": { "label": "Two", "url": "/2" } } ],
          "hero": { "key": "h", "type": "hero", "fields": { "headline": "A", "seo": null } },
          "sections": [
            { "key": "a", "type": "hero", "fields": { "headline": "A", "seo": { "title": "x", "noIndex": false } } },
            { "key": "b", "type": "hero", "fields": { "headline": "B", "seo": null } },
            { "key": "f", "type": "faq", "fields": { "items": [ { "key": "q1", "type": "faq", "fields": { "items": [], "title": "Q?" } } ], "title": null } }
          ]
        }
        """;

    private const string After = """
        {
          "heading": "H",
          "seo": { "title": "Old", "noIndex": true },
          "links": [ { "key": "l1", "fields": { "label": "One", "url": "/one" } }, { "key": "l2", "fields": { "label": "Deux", "url": "/2" } } ],
          "hero": { "key": "h", "type": "hero", "fields": { "headline": "B", "seo": null } },
          "sections": [
            { "key": "a", "type": "hero", "fields": { "headline": "A2", "seo": { "title": "y", "noIndex": false } } },
            { "key": "b", "type": "faq", "fields": { "items": [], "title": "Now a FAQ" } },
            { "key": "f", "type": "faq", "fields": { "items": [ { "key": "q1", "type": "faq", "fields": { "items": [], "title": "Q!" } } ], "title": null } }
          ]
        }
        """;

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    private static PatchOutcome Patch(JsonObject current, JsonObject? set, IReadOnlyList<FieldOp>? ops = null, IReadOnlyList<string>? unset = null) =>
        Drafts.Apply(current, Drafts.Prepare(Page, current, FieldOps.Apply(Page, current, set, ops, unset), unset, new ValueNormalizer(Schema)));

    private static string Paths(IEnumerable<FieldChange> changes) => string.Join(" ", changes.Select(c => c.Path));

    [Fact]
    public void Every_path_a_diff_reports_can_be_set_back_to_its_value()
    {
        var before = Parse(Before);
        var after = Parse(After);
        var diff = FieldChanges.Between(Page, before, after, Drafts.ChangedFields(Page, after, before));
        Assert.Equal("seo.noIndex links[k:l1].url links[k:l2].label hero.headline sections[k:a].headline sections[k:a].seo.title sections[k:b] sections[k:f].items[k:q1].title",
            Paths(diff));

        // One at a time: the write reports the same change.
        foreach (var change in diff)
        {
            var written = Patch(before, new JsonObject { [change.Path] = change.After?.DeepClone() });
            var reported = Assert.Single(written.Changes);
            Assert.Equal(change.Path, reported.Path);
            Assert.True(JsonNode.DeepEquals(change.After, reported.After), $"{change.Path}: {reported.After?.ToJsonString()}");
            Assert.Equal(change.Component, reported.Component);
        }

        // All together: the value after.
        var set = new JsonObject();
        foreach (var change in diff)
        {
            set[change.Path] = change.After?.DeepClone();
        }
        var all = Patch(before, set);
        Assert.Empty(Drafts.ChangedFields(Page, all.Snapshot, after));
        Assert.Equal(Paths(diff), Paths(all.Changes));
    }

    [Fact]
    public void An_item_of_a_plain_object_list_is_addressed_by_key_like_a_component()
    {
        var before = Parse(Before);
        var replaced = Patch(before, new JsonObject { ["links[k:l2]"] = JsonNode.Parse("""{ "fields": { "label": "Two", "url": "/two" } }""") });
        Assert.Equal("l2", (string?)replaced.Snapshot["links"]![1]!["key"]);
        Assert.Equal("links[k:l2].url", Paths(replaced.Changes));
        Assert.Null(replaced.Changes[0].Component);

        // The item's fields are checked like the object's.
        var unknown = Assert.Throws<ProblemException>(() => Patch(before, new JsonObject { ["links[k:l1].nope"] = "x" }));
        Assert.Equal("unknownField", unknown.Problem.Reason);
        var missing = Assert.Throws<ProblemException>(() => Patch(before, new JsonObject { ["links[k:zz].url"] = "x" }));
        Assert.Equal("badPath", missing.Problem.Reason);
        var unkeyed = Assert.Throws<ProblemException>(() => Patch(before, new JsonObject { ["links.url"] = "x" }));
        Assert.Equal("badPath", unkeyed.Problem.Reason);
        var unset = Assert.Throws<ProblemException>(() => Patch(before, null, unset: ["links[k:l1]"]));
        Assert.Equal("badInput", unset.Problem.Reason);
    }

    [Fact]
    public void A_set_inside_an_item_an_op_moves_moves_with_it()
    {
        var before = Parse(Before);
        var outcome = Patch(before, new JsonObject { ["sections[k:a].headline"] = "A2", ["links[k:l1].url"] = "/one" },
            [new FieldOp("move", "sections", Key: "a", After: "f"), new FieldOp("move", "links", Key: "l1")]);
        Assert.Equal(["b", "f", "a"], outcome.Snapshot["sections"]!.AsArray().Select(s => (string?)s!["key"]));
        Assert.Equal("A2", (string?)outcome.Snapshot["sections"]![2]!["fields"]!["headline"]);
        Assert.Equal(["l2", "l1"], outcome.Snapshot["links"]!.AsArray().Select(s => (string?)s!["key"]));
        Assert.Equal("/one", (string?)outcome.Snapshot["links"]![1]!["fields"]!["url"]);
        // Reported once, by the list: the field inside the item, and the order.
        Assert.Equal("sections[k:a].headline sections#order links[k:l1].url links#order", Paths(outcome.Changes));
        Assert.Equal(["links", "sections"], outcome.ChangedFields.Order());

        // An op on a nested list and one on the list around it compose too.
        var nested = Patch(before, new JsonObject { ["sections[k:f].items[k:q1].title"] = "Q!" },
            [new FieldOp("move", "sections", Key: "f", Before: "a"), new FieldOp("insert", "sections[k:f].items", Value: JsonNode.Parse("""{ "key": "q2", "type": "faq", "fields": { "title": "More?" } }"""))]);
        var faq = nested.Snapshot["sections"]![0]!;
        Assert.Equal("f", (string?)faq["key"]);
        Assert.Equal(["q1", "q2"], faq["fields"]!["items"]!.AsArray().Select(i => (string?)i!["key"]));
        Assert.Equal("Q!", (string?)faq["fields"]!["items"]![0]!["fields"]!["title"]);

        // An item an insert adds with its key can be set inside in the same patch.
        var inserted = Patch(before, new JsonObject { ["sections[k:n].headline"] = "Fresh" },
            [new FieldOp("insert", "sections", Before: "a", Value: JsonNode.Parse("""{ "key": "n", "type": "hero", "fields": { "headline": "Draft" } }"""))]);
        Assert.Equal("Fresh", (string?)inserted.Snapshot["sections"]![0]!["fields"]!["headline"]);
        Assert.Equal("sections[k:n] sections#order", Paths(inserted.Changes));
    }

    [Fact]
    public void A_set_inside_an_item_an_op_removes_is_refused_rather_than_lost()
    {
        var before = Parse(Before);
        var removed = Assert.Throws<ProblemException>(() => Patch(before, new JsonObject { ["sections[k:a].headline"] = "A2" }, [new FieldOp("remove", "sections", Key: "a")]));
        Assert.Equal("badPath", removed.Problem.Reason);
        Assert.Contains("'sections'", removed.Problem.Detail);
        Assert.Throws<ProblemException>(() => Patch(before, new JsonObject { ["links[k:l1]"] = JsonNode.Parse("""{ "fields": { "label": "x" } }""") }, [new FieldOp("remove", "links", Key: "l1")]));
        Assert.Throws<ProblemException>(() => Patch(before, null, [new FieldOp("remove", "sections", Key: "a")], ["sections[k:a].seo"]));

        // An op inside a value the patch sets whole (or unsets) is refused: which list would it change?
        var inside = Assert.Throws<ProblemException>(() => Patch(before, new JsonObject { ["sections[k:f]"] = JsonNode.Parse("""{ "type": "faq", "fields": { "items": [] } }""") },
            [new FieldOp("remove", "sections[k:f].items", Key: "q1")]));
        Assert.Equal("badPath", inside.Problem.Reason);
        Assert.Throws<ProblemException>(() => Patch(before, null, [new FieldOp("remove", "sections", Key: "a")], ["sections"]));
    }

    [Fact]
    public void A_path_inside_a_value_set_whole_applies_on_top_of_it()
    {
        var before = Parse(Before);
        var outcome = Patch(before, new JsonObject { ["seo.title"] = "Inner", ["seo"] = JsonNode.Parse("""{ "title": "Outer", "noIndex": true }""") });
        Assert.Equal("Inner", (string?)outcome.Snapshot["seo"]!["title"]);
        Assert.True((bool)outcome.Snapshot["seo"]!["noIndex"]!);
        Assert.Equal("seo.title seo.noIndex", Paths(outcome.Changes));
    }
}
