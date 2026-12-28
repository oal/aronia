using System.Text.Json;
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

    [Fact]
    public void An_insert_op_keys_items_only_in_keyed_lists_and_only_when_the_key_is_missing_or_null()
    {
        var before = Parse(Before);
        static JsonObject Link(string label, JsonNode? key = null, bool hasKey = false)
        {
            var item = new JsonObject { ["fields"] = new JsonObject { ["label"] = label, ["url"] = "/new" } };
            if (hasKey)
            {
                item["key"] = key;
            }
            return item;
        }

        // Missing and explicit null keys get a new text key; a non-text key is left for normalisation to refuse.
        var missing = FieldOps.Apply(Page, before, null, [new FieldOp("insert", "links", Value: Link("Missing"))])!;
        var missingLinks = missing["links"]!.AsArray();
        var missingKey = missingLinks[missingLinks.Count - 1]!["key"];
        Assert.Equal(JsonValueKind.String, missingKey!.GetValueKind());

        var nulled = FieldOps.Apply(Page, before, null, [new FieldOp("insert", "links", Value: Link("Null", null, hasKey: true))])!;
        var nulledLinks = nulled["links"]!.AsArray();
        var nullKey = nulledLinks[nulledLinks.Count - 1]!["key"];
        Assert.Equal(JsonValueKind.String, nullKey!.GetValueKind());

        var numeric = Link("Number", 5, hasKey: true);
        var kept = FieldOps.Apply(Page, before, null, [new FieldOp("insert", "links", Value: numeric)])!;
        var keptLinks = kept["links"]!.AsArray();
        Assert.Equal(5, (int?)keptLinks[keptLinks.Count - 1]!["key"]);
        var refused = Assert.Throws<ProblemException>(() => Patch(before, null, [new FieldOp("insert", "links", Value: numeric)]));
        Assert.Equal("fieldInvalid", refused.Problem.Reason);

        // Component lists get a key too, and leave a non-text key on the component.
        var component = new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "New" } };
        var sections = FieldOps.Apply(Page, before, null, [new FieldOp("insert", "sections", Value: component)])!;
        var addedSections = sections["sections"]!.AsArray();
        Assert.Equal(JsonValueKind.String, addedSections[addedSections.Count - 1]!["key"]!.GetValueKind());
        var numericComponent = new JsonObject { ["key"] = 5, ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Bad" } };
        var keptComponent = FieldOps.Apply(Page, before, null, [new FieldOp("insert", "sections", Value: numericComponent)])!;
        var keptSections = keptComponent["sections"]!.AsArray();
        Assert.Equal(5, (int?)keptSections[keptSections.Count - 1]!["key"]);
        var componentRefused = Assert.Throws<ProblemException>(() => Patch(before, null, [new FieldOp("insert", "sections", Value: numericComponent)]));
        Assert.Equal("fieldInvalid", componentRefused.Problem.Reason);
    }

    [Fact]
    public void Ops_on_a_list_give_what_applying_them_one_by_one_gives()
    {
        var random = new Random(20261223);
        for (var round = 0; round < 300; round++)
        {
            var before = new JsonObject { ["heading"] = "H", ["links"] = new JsonArray([.. Enumerable.Range(0, random.Next(6)).Select(i => (JsonNode)Link("s" + i))]) };
            var model = before["links"]!.AsArray().Select(i => (string)i!["key"]!).ToList();
            var ops = new List<FieldOp>();
            var refused = false;
            for (var i = 0; i < 12 && !refused; i++)
            {
                // Now and then a key the list doesn't have (any more), or one it has already.
                string Any() => random.Next(12) == 0 || model.Count == 0 ? "gone" : model[random.Next(model.Count)];
                var (after, beside) = random.Next(3) switch { 0 => (Any(), null), 1 => (null, Any()), _ => ((string?)null, (string?)null) };
                var kind = random.Next(3);
                var key = kind == 0 ? random.Next(12) == 0 ? Any() : "n" + i : Any();
                ops.Add(kind switch
                {
                    0 => new FieldOp("insert", "links", After: after, Before: beside, Value: Link(key)),
                    1 => new FieldOp("move", "links", key, after, beside),
                    _ => new FieldOp("remove", "links", key),
                });
                refused = kind == 0 ? model.Contains(key) : !model.Remove(key);
                if (!refused && kind != 2)
                {
                    var at = after is not null ? model.IndexOf(after) + 1 : beside is not null ? model.IndexOf(beside) : model.Count;
                    refused = after is not null ? at == 0 : at < 0;
                    if (!refused)
                    {
                        model.Insert(at, key);
                    }
                }
            }
            if (refused)
            {
                Assert.Throws<ProblemException>(() => FieldOps.Apply(Page, before, null, ops));
                continue;
            }
            Assert.Equal(model, FieldOps.Apply(Page, before, null, ops)!["links"]!.AsArray().Select(i => (string)i!["key"]!));
        }

        static JsonObject Link(string key) => new() { ["key"] = key, ["fields"] = new JsonObject { ["label"] = key, ["url"] = null } };
    }

    [Fact]
    [Trait("Timing", "true")]
    public void A_patch_with_many_paths_and_ops_reads_a_long_list_once()
    {
        const int Items = 20_000;
        var before = Parse(Before);
        before["links"] = new JsonArray([.. Enumerable.Range(0, Items).Select(i => (JsonNode)new JsonObject
        {
            ["key"] = "i" + i, ["fields"] = new JsonObject { ["label"] = "x", ["url"] = null },
        })]);
        var set = new JsonObject();
        for (var i = 1; i <= UpdateEntry.MaxPaths; i++)
        {
            set[$"links[k:i{Items - i}].label"] = "y";
        }
        var ops = Enumerable.Range(1, UpdateEntry.MaxOps).Select(i => new FieldOp("move", "links", "i" + (Items - i), Before: "i" + (Items - i - 1))).ToList();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Patch(before, new JsonObject { ["links[k:i0].label"] = "y" }, [ops[0]]);
        var one = clock.Elapsed;
        clock.Restart();
        var outcome = Patch(before, set, ops);
        clock.Stop();
        Assert.Equal(UpdateEntry.MaxPaths, outcome.Snapshot["links"]!.AsArray().Count(i => (string?)i!["fields"]!["label"] == "y"));
        // About what one path and one op cost, which is reading the list (paths by items would be a hundred times that).
        Assert.True(clock.Elapsed < (one * 10) + TimeSpan.FromSeconds(2), $"took {clock.Elapsed}, one {one}");
    }

    [Fact]
    public void A_path_far_deeper_than_a_value_can_be_is_refused_at_once()
    {
        var deep = "seo" + string.Concat(Enumerable.Repeat(".title", 200_000));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var refused = Assert.Throws<ProblemException>(() => Patch(Parse(Before), new JsonObject { [deep] = "x", [deep + ".title"] = "y" }));
        Assert.Equal("badPath", refused.Problem.Reason);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
    }
}
