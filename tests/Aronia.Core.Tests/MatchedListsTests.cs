using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>
/// Matched lists: the pure carry function over every shape it walks (items, nested lists, plain objects, single
/// components, recursive components, invariant values holding lists, shared components, moves and swaps), key settling
/// for whole lists written without nested keys, and that its steps grow linearly with the list's size.
/// </summary>
public sealed partial class MatchedListsTests
{
    private static readonly ContentSchema Schema = ContentSchema.Parse("""
        {
          "formatVersion": 1,
          "hash": "sha256:matched-lists",
          "sites": [ { "id": "main", "locales": ["en", "nb"], "defaultLocale": "en", "urlStrategy": "localePrefix" } ],
          "types": [
            {
              "key": "form", "name": "Form", "kind": "entry", "localized": true, "titleField": "title", "route": null,
              "fields": [
                { "key": "title", "kind": "text", "format": null, "required": false, "nullable": true, "localized": true, "default": null, "constraints": {}, "builtIn": false },
                { "key": "inputs", "kind": "components", "format": null, "required": false, "nullable": false, "localized": true, "matched": true, "default": [], "constraints": {}, "builtIn": false, "components": ["input"] },
                { "key": "more", "kind": "components", "format": null, "required": false, "nullable": false, "localized": true, "matched": true, "default": [], "constraints": {}, "builtIn": false, "components": ["input"] },
                { "key": "ordinary", "kind": "components", "format": null, "required": false, "nullable": false, "localized": true, "default": [], "constraints": {}, "builtIn": false, "components": ["input"] }
              ]
            },
            {
              "key": "input", "name": "Input", "kind": "component", "localized": false, "titleField": null, "route": null, "standalone": false,
              "fields": [
                { "key": "label", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "name", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "matchedInvariant": true, "default": null, "constraints": {}, "builtIn": false },
                { "key": "options", "kind": "components", "format": null, "required": false, "nullable": false, "localized": false, "default": [], "constraints": {}, "builtIn": false, "components": ["option"] },
                { "key": "choices", "kind": "objects", "format": null, "required": false, "nullable": false, "localized": false, "default": [], "constraints": {}, "builtIn": false, "object": "choice" },
                { "key": "detail", "kind": "object", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "object": "choice" },
                { "key": "extra", "kind": "component", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "components": ["extra"] },
                { "key": "fixed", "kind": "objects", "format": null, "required": false, "nullable": false, "localized": false, "matchedInvariant": true, "default": [], "constraints": {}, "builtIn": false, "object": "choice" },
                { "key": "fixedOptions", "kind": "components", "format": null, "required": false, "nullable": false, "localized": false, "matchedInvariant": true, "default": [], "constraints": {}, "builtIn": false, "components": ["option"] },
                { "key": "tree", "kind": "component", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "components": ["treeNode"] },
                { "key": "shared", "kind": "component", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "components": ["hero"] },
                { "key": "bag", "kind": "object", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "object": "bag" }
              ]
            },
            {
              "key": "hero", "name": "Hero", "kind": "component", "localized": false, "titleField": "headline", "route": null, "standalone": true,
              "fields": [
                { "key": "headline", "kind": "text", "format": null, "required": true, "nullable": false, "localized": true, "default": null, "constraints": {}, "builtIn": false }
              ]
            },
            {
              "key": "option", "name": "Option", "kind": "component", "localized": false, "titleField": null, "route": null, "standalone": false,
              "fields": [
                { "key": "value", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "matchedInvariant": true, "default": null, "constraints": {}, "builtIn": false },
                { "key": "text", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "options", "kind": "components", "format": null, "required": false, "nullable": false, "localized": false, "default": [], "constraints": {}, "builtIn": false, "components": ["option"] },
                { "key": "child", "kind": "component", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "components": ["option"] }
              ]
            },
            {
              "key": "extra", "name": "Extra", "kind": "component", "localized": false, "titleField": null, "route": null, "standalone": false,
              "fields": [
                { "key": "title", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "code", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "matchedInvariant": true, "default": null, "constraints": {}, "builtIn": false }
              ]
            },
            {
              "key": "treeNode", "name": "TreeNode", "kind": "component", "localized": false, "titleField": null, "route": null, "standalone": false,
              "fields": [
                { "key": "code", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "matchedInvariant": true, "default": null, "constraints": {}, "builtIn": false },
                { "key": "label", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "children", "kind": "components", "format": null, "required": false, "nullable": false, "localized": false, "default": [], "constraints": {}, "builtIn": false, "components": ["treeNode"] }
              ]
            }
          ],
          "objects": [
            {
              "name": "choice",
              "fields": [
                { "key": "value", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "matchedInvariant": true, "default": null, "constraints": {}, "builtIn": false },
                { "key": "text", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }
              ]
            },
            {
              "name": "bag",
              "fields": [
                { "key": "value", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "extra", "kind": "component", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "components": ["extra"] }
              ]
            }
          ]
        }
        """);

    private static readonly FieldSchema Inputs = Schema.FindType("form")!.FindField("inputs")!;

    private static JsonObject Option(string key, string? value = null, string? text = null, JsonObject? child = null) => new()
    {
        ["key"] = key,
        ["type"] = "option",
        ["fields"] = new JsonObject { ["value"] = value, ["text"] = text, ["child"] = child },
    };

    private static JsonObject Choice(string key, string? value = null, string? text = null) => new()
    {
        ["key"] = key,
        ["fields"] = new JsonObject { ["value"] = value, ["text"] = text },
    };

    private static JsonObject Extra(string key, string? code = null, string? title = null) => new()
    {
        ["key"] = key,
        ["type"] = "extra",
        ["fields"] = new JsonObject { ["code"] = code, ["title"] = title },
    };

    private static JsonObject Tree(string key, string? code, string? label, params JsonObject[] children) => new()
    {
        ["key"] = key,
        ["type"] = "treeNode",
        ["fields"] = new JsonObject { ["code"] = code, ["label"] = label, ["children"] = new JsonArray([.. children]) },
    };

    private static JsonObject FieldSet(string key, string type, string? label, string? name, JsonArray? options = null, JsonArray? choices = null,
        JsonObject? extra = null, JsonArray? @fixed = null, JsonObject? tree = null, JsonObject? detail = null, JsonObject? shared = null,
        JsonArray? fixedOptions = null) => new()
    {
        ["key"] = key,
        ["type"] = type,
        ["fields"] = new JsonObject
        {
            ["label"] = label,
            ["name"] = name,
            ["options"] = options ?? new JsonArray(),
            ["choices"] = choices ?? new JsonArray(),
            ["detail"] = detail,
            ["extra"] = extra,
            ["fixed"] = @fixed ?? new JsonArray(),
            ["fixedOptions"] = fixedOptions ?? new JsonArray(),
            ["tree"] = tree,
            ["shared"] = shared,
            ["bag"] = null,
        },
    };

    private static JsonObject SharedHero() => new()
    {
        ["key"] = "s1",
        ["type"] = "hero",
        ["sys"] = new JsonObject { ["ref"] = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" },
    };

    private static JsonObject EmbeddedHero(string? headline) => new()
    {
        ["key"] = "s1",
        ["type"] = "hero",
        ["fields"] = new JsonObject { ["headline"] = headline },
    };

    private static JsonArray List(params JsonObject[] items) => new([.. items]);

    private static MatchedListCarry Carry(JsonArray? before, JsonArray? after, JsonArray? other) =>
        MatchedLists.Carry(Schema, Inputs, MatchedContext.Entry, before, after, other);

    private static JsonArray Restore(JsonArray? version, JsonArray? current) =>
        MatchedLists.Restore(Schema, Inputs, MatchedContext.Entry, version, current);

    private static JsonObject Bag(string value, JsonObject? extra) => new()
    {
        ["value"] = value,
        ["extra"] = extra,
    };

    private static void Settle(JsonNode? previous, JsonNode? next, string pointer, List<WriteWarning> warnings, HashSet<string> used,
        FieldSchema? rootField = null, JsonNode? wholePrevious = null, Func<JsonNode?>? wholeNext = null, bool replaceItem = false) =>
        new MatchedLists.KeySettlement(Schema, warnings, used).For(rootField, wholePrevious, wholeNext)
            .Settle(Inputs, MatchedContext.Entry, previous, next, pointer, inheritUnmatched: true, replaceItem);

    private static JsonObject? Item(JsonArray list, string key) =>
        list.OfType<JsonObject>().SingleOrDefault(i => (string?)i["key"] == key);

    private static JsonObject FieldsOf(JsonObject item) => (JsonObject)item["fields"]!;

    private static JsonNode? Nested(JsonObject item, string field) => FieldsOf(item)[field];

    [Fact]
    public void It_applies_only_the_difference_added_removed_reordered_and_invariant_values_changed()
    {
        var before = List(
            FieldSet("a", "input", "Label A en", "code-a"),
            FieldSet("b", "input", "Label B en", "old-b"),
            FieldSet("c", "input", "Label C en", "code-c"));
        var after = List(
            FieldSet("b", "input", "Label B en, edited only in en", "new-b"),
            FieldSet("d", "input", "Label D en", "code-d"),
            FieldSet("a", "input", "Label A en, edited only in en", "code-a"));
        var other = List(
            FieldSet("a", "input", "Etikett A nb", "code-a"),
            FieldSet("b", "input", "Etikett B nb", "old-b"),
            FieldSet("c", "input", "Etikett C nb", "code-c"));

        var result = Carry(before, after, other);

        Assert.True(result.Changed);
        Assert.Equal(["b", "d", "a"], result.List.Select(i => (string?)i!["key"]));
        // The edits of texts in the write language do not cross.
        Assert.Equal("Etikett B nb", (string?)Nested(Item(result.List, "b")!, "label"));
        Assert.Equal("Etikett A nb", (string?)Nested(Item(result.List, "a")!, "label"));
        // Invariant values do.
        Assert.Equal("new-b", (string?)Nested(Item(result.List, "b")!, "name"));
        Assert.Equal("old-b", (string?)Nested(Item(other, "b")!, "name"));
        // A new item has the same key, type and invariant values and defaults for its texts.
        var added = Item(result.List, "d")!;
        Assert.Equal("input", (string?)added["type"]);
        Assert.Equal("code-d", (string?)Nested(added, "name"));
        Assert.Null((string?)Nested(added, "label"));
        // A removed item goes, and the other language's text in it is reported as lost.
        Assert.Null(Item(result.List, "c"));
        Assert.True(result.OtherLostTexts);
        Assert.True(result.WriterLostTexts);
    }

    [Fact]
    public void An_item_only_the_other_language_has_keeps_its_place_and_a_move_still_carries()
    {
        var other = List(FieldSet("a", "input", "A nb", "inv-a"), FieldSet("b", "input", "B nb", "inv-b"));
        var added = List(FieldSet("b", "input", "B en", "inv-b"));

        var kept = Carry(null, added, other);

        Assert.False(kept.Changed);
        Assert.Equal(["a", "b"], kept.List.Select(i => (string?)i!["key"]));
        Assert.Equal("A nb", (string?)Nested(Item(kept.List, "a")!, "label"));
        Assert.Equal("B nb", (string?)Nested(Item(kept.List, "b")!, "label"));

        var moved = List(FieldSet("b", "input", "B en", "inv-b"), FieldSet("a", "input", "A en", "inv-a"));
        var result = Carry(null, moved, other);
        Assert.True(result.Changed);
        Assert.Equal(["b", "a"], result.List.Select(i => (string?)i!["key"]));
        Assert.Equal("A nb", (string?)Nested(Item(result.List, "a")!, "label"));
        Assert.Equal("B nb", (string?)Nested(Item(result.List, "b")!, "label"));
    }

    [Fact]
    public void Text_edited_only_in_one_language_changes_nothing_in_the_other()
    {
        var before = List(FieldSet("a", "input", "old", "code"));
        var after = List(FieldSet("a", "input", "new in en", "code"));
        var other = List(FieldSet("a", "input", "nb text", "code"));

        var result = Carry(before, after, other);

        Assert.False(result.Changed);
        Assert.Equal("nb text", (string?)Nested(Item(result.List, "a")!, "label"));
        Assert.False(result.OtherLostTexts);
        Assert.False(result.WriterLostTexts);
    }

    [Fact]
    public void A_text_only_change_inside_items_with_nested_lists_changes_nothing_in_the_other()
    {
        var before = List(FieldSet("a", "input", "A en", "n"), FieldSet("b", "input", "B en", "n-b", options: List(Option("o1", "v1", "Option en")), choices: List(Choice("c1", "cv1", "Choice en"))));
        var after = List(FieldSet("b", "input", "B en, edited", "n-b", options: List(Option("o1", "v1", "Option en")), choices: List(Choice("c1", "cv1", "Choice en"))),
            FieldSet("a", "input", "A en", "n"));
        var other = List(FieldSet("a", "input", "A nb", "n"), FieldSet("b", "input", "B nb", "n-b", options: List(Option("o1", "v1", "Valg nb")), choices: List(Choice("c1", "cv1", "Valg C nb"))));
        var moved = MatchedLists.Carry(Schema, Inputs, MatchedContext.Entry, new JsonArray(before[0]!.DeepClone(), before[1]!.DeepClone()),
            new JsonArray(after[0]!.DeepClone(), after[1]!.DeepClone()), other);
        // The move changes the order (and so the other language), and its items' nested lists stay as the other language had them.
        Assert.True(moved.Changed);
        Assert.Equal("Valg nb", (string?)Nested(Item(moved.List, "b")!, "options")![0]!["fields"]!["text"]);
        var carriedOfText = MatchedLists.Carry(Schema, Inputs, MatchedContext.Entry,
            List(FieldSet("b", "input", "B en", "n-b", options: List(Option("o1", "v1", "Option en")), choices: List(Choice("c1", "cv1", "Choice en"))), FieldSet("a", "input", "A en", "n")),
            List(FieldSet("b", "input", "B en, edited", "n-b", options: List(Option("o1", "v1", "Option en")), choices: List(Choice("c1", "cv1", "Choice en"))), FieldSet("a", "input", "A en", "n")),
            moved.List);
        Assert.False(carriedOfText.Changed);
    }

    [Fact]
    public void Nested_component_lists_and_lists_of_plain_objects_carry_by_key_with_their_invariant_fields()
    {
        var before = List(FieldSet("a", "input", "A", "n",
            options: List(Option("o1", "v1", "Option 1 en"), Option("o2", "v2", "Option 2 en")),
            choices: List(Choice("c1", "x1", "Choice 1 en"))));
        var after = List(FieldSet("a", "input", "A", "n",
            options: List(Option("o2", "v2-changed", "Option 2 en"), Option("o3", "v3", "Option 3 en")),
            choices: List(Choice("c1", "x2-changed", "Choice 1 en"), Choice("c2", "x3", "Choice 2 en"))));
        var other = List(FieldSet("a", "input", "A nb", "n",
            options: List(Option("o1", "v1", "Valg 1 nb"), Option("o2", "v2", "Valg 2 nb")),
            choices: List(Choice("c1", "x1", "Valg C1 nb"))));

        var result = Carry(before, after, other);

        Assert.True(result.Changed);
        Assert.True(result.OtherLostTexts);
        var input = Item(result.List, "a")!;
        var options = Nested(input, "options")!.AsArray();
        Assert.Equal(["o2", "o3"], options.Select(o => (string?)o!["key"]));
        Assert.Equal("Valg 2 nb", (string?)options[0]!["fields"]!["text"]);
        Assert.Equal("v2-changed", (string?)options[0]!["fields"]!["value"]);
        Assert.Equal("v3", (string?)options[1]!["fields"]!["value"]);
        Assert.Null((string?)options[1]!["fields"]!["text"]);
        var choices = Nested(input, "choices")!.AsArray();
        Assert.Equal(["c1", "c2"], choices.Select(c => (string?)c!["key"]));
        Assert.Equal("Valg C1 nb", (string?)choices[0]!["fields"]!["text"]);
        Assert.Equal("x2-changed", (string?)choices[0]!["fields"]!["value"]);
        Assert.Equal("x3", (string?)choices[1]!["fields"]!["value"]);
        Assert.Null((string?)choices[1]!["fields"]!["text"]);
    }

    [Fact]
    public void An_invariant_value_holding_a_list_carries_whole_including_its_texts()
    {
        var before = List(FieldSet("a", "input", "A", "n", @fixed: List(Choice("f1", "v1", "Old one"))));
        var after = List(FieldSet("a", "input", "A", "n", @fixed: List(Choice("f2", "v2", "New two"), Choice("f1", "v1-changed", "New one"))));
        var other = List(FieldSet("a", "input", "A nb", "n", @fixed: List(Choice("f1", "v1", "Gammel en"))));

        var result = Carry(before, after, other);

        var fixedList = Nested(Item(result.List, "a")!, "fixed")!.AsArray();
        Assert.Equal(["f2", "f1"], fixedList.Select(c => (string?)c!["key"]));
        Assert.Equal("New two", (string?)fixedList[0]!["fields"]!["text"]);
        Assert.Equal("New one", (string?)fixedList[1]!["fields"]!["text"]);
        Assert.Equal("v1-changed", (string?)fixedList[1]!["fields"]!["value"]);
        // Unchanged invariant values leave the other language as it is.
        Assert.False(Carry(before, before, other).Changed);
    }

    [Fact]
    public void A_recursive_component_in_a_matched_item_carries_its_invariant_values_and_single_components()
    {
        var before = List(FieldSet("a", "input", "A", "n",
            tree: Tree("t1", "root-en", "Root en", Tree("t2", "old-code", "Child en"))));
        var after = List(FieldSet("a", "input", "A", "n",
            tree: Tree("t1", "root-en", "Root en", Tree("t2", "new-code", "Child en", Tree("t3", "leaf-code", "Leaf en")))));
        var other = List(FieldSet("a", "input", "A nb", "n",
            tree: Tree("t1", "root-en", "Rot nb", Tree("t2", "old-code", "Barn nb"))));

        var result = Carry(before, after, other);

        var root = Nested(Item(result.List, "a")!, "tree")!.AsObject();
        Assert.Equal("Rot nb", (string?)root["fields"]!["label"]);
        var child = root["fields"]!["children"]![0]!.AsObject();
        Assert.Equal("Barn nb", (string?)child["fields"]!["label"]);
        Assert.Equal("new-code", (string?)child["fields"]!["code"]);
        var leaf = child["fields"]!["children"]!.AsArray().Single()!.AsObject();
        Assert.Equal("leaf-code", (string?)leaf["fields"]!["code"]);
        Assert.Null((string?)leaf["fields"]!["label"]);
        Assert.Equal("t3", (string?)leaf["key"]);
    }

    [Fact]
    public void A_single_plain_object_in_an_item_is_set_cleared_and_given_to_new_items_with_invariant_values_and_defaults()
    {
        var before = List(FieldSet("a", "input", "A en", "n"));
        var after = List(FieldSet("a", "input", "A en", "n", detail: new JsonObject { ["value"] = "v1", ["text"] = "Text en" }));
        var other = List(FieldSet("a", "input", "A nb", "n"));
        var result = Carry(before, after, other);
        Assert.True(result.Changed);
        var detail = Nested(Item(result.List, "a")!, "detail")!.AsObject();
        Assert.Equal("v1", (string?)detail["value"]);
        Assert.Null((string?)detail["text"]);

        // A language that already has the object keeps its text while the writer's invariant value follows.
        var otherWithDetailAtStart = List(FieldSet("a", "input", "A nb", "n", detail: new JsonObject { ["value"] = "old", ["text"] = "Text nb" }));
        var over = Carry(before, after, otherWithDetailAtStart);
        var overDetail = Nested(Item(over.List, "a")!, "detail")!.AsObject();
        Assert.Equal("v1", (string?)overDetail["value"]);
        Assert.Equal("Text nb", (string?)overDetail["text"]);

        // A missing counterpart stays missing when the write neither sets nor clears the object, as for a single component.
        var changed = List(FieldSet("a", "input", "A en", "n", detail: new JsonObject { ["value"] = "v2", ["text"] = "Text en 2" }));
        var missing = Carry(after, changed, other);
        Assert.Null(Nested(Item(missing.List, "a")!, "detail"));

        // Clearing follows, and lost texts in either language are reported.
        var otherWithDetail = List(FieldSet("a", "input", "A nb", "n", detail: new JsonObject { ["value"] = "old", ["text"] = "Text nb" }));
        var cleared = Carry(after, before, otherWithDetail);
        Assert.True(cleared.Changed);
        Assert.Null(Nested(Item(cleared.List, "a")!, "detail"));
        Assert.True(cleared.OtherLostTexts);
        Assert.True(cleared.WriterLostTexts);

        // An existing object in both languages keeps each language's text; a new item gets the object with defaults for them.
        var textEdit = List(FieldSet("a", "input", "A en", "n", detail: new JsonObject { ["value"] = "v1", ["text"] = "Text en edited" }));
        var kept = Carry(after, textEdit, otherWithDetail);
        Assert.False(kept.Changed);
        var addedAfter = List(FieldSet("b", "input", "B en", "n", detail: new JsonObject { ["value"] = "v3", ["text"] = "Text b" }));
        var added = Carry(before, addedAfter, other);
        var addedDetail = Nested(Item(added.List, "b")!, "detail")!.AsObject();
        Assert.Equal("v3", (string?)addedDetail["value"]);
        Assert.Null((string?)addedDetail["text"]);
    }

    [Fact]
    public void A_single_component_in_an_item_pairs_by_type_and_carries_invariant_fields_only_on_the_same_type()
    {
        var before = List(FieldSet("a", "input", "A", "n", extra: Extra("e1", "old-code", "Text en")));
        var after = List(FieldSet("a", "input", "A", "n", extra: Extra("e1", "new-code", "Text en, edited")));
        var other = List(FieldSet("a", "input", "A nb", "n", extra: Extra("e1", "old-code", "Tekst nb")));

        var carried = Carry(before, after, other);
        var carriedExtra = Nested(Item(carried.List, "a")!, "extra")!.AsObject();
        Assert.Equal("Tekst nb", (string?)carriedExtra["fields"]!["title"]);
        Assert.Equal("new-code", (string?)carriedExtra["fields"]!["code"]);
        // A single component pairs by key wherever it stands; the language keeps its own texts.
        Assert.Equal("e1", (string?)carriedExtra["key"]);
        Assert.False(carried.OtherLostTexts);

        // Changing its type gives the other language the new type with invariant values and defaults, and reports the old text.
        var changedType = List(FieldSet("a", "input", "A", "n", extra: Extra("e1", "new-code", "Text en")));
        changedType[0]!["fields"]!["extra"] = new JsonObject
        {
            ["key"] = "e1",
            ["type"] = "option",
            ["fields"] = new JsonObject { ["value"] = "inv", ["text"] = "en text" },
        };
        var replaced = Carry(before, changedType, other);
        var replacedExtra = Nested(Item(replaced.List, "a")!, "extra")!.AsObject();
        Assert.Equal("option", (string?)replacedExtra["type"]);
        Assert.Equal("inv", (string?)replacedExtra["fields"]!["value"]);
        Assert.Null((string?)replacedExtra["fields"]!["text"]);
        Assert.True(replaced.OtherLostTexts);
        Assert.True(replaced.WriterLostTexts);

        // Setting it where the other language had none, and clearing it.
        var none = List(FieldSet("a", "input", "A", "n"));
        var set = Carry(none, after, none);
        var setExtra = Nested(Item(set.List, "a")!, "extra")!.AsObject();
        Assert.Equal("extra", (string?)setExtra["type"]);
        Assert.Equal("new-code", (string?)setExtra["fields"]!["code"]);
        Assert.Null((string?)setExtra["fields"]!["title"]);
        var cleared = Carry(before, none, other);
        Assert.Null(Nested(Item(cleared.List, "a")!, "extra"));
        Assert.True(cleared.OtherLostTexts);
        Assert.True(cleared.WriterLostTexts);
    }

    [Fact]
    public void A_component_type_used_in_a_matched_and_an_ordinary_list_is_matched_only_in_the_matched_one()
    {
        // The same input component type is allowed in the ordinary field, which is not a matched list.
        var ordinary = Schema.FindType("form")!.FindField("ordinary")!;
        Assert.False(ordinary.IsMatchedList(MatchedContext.Entry));
        Assert.True(Inputs.IsMatchedList(MatchedContext.Entry));

        var before = List(FieldSet("a", "input", "A", "n"));
        var after = List(FieldSet("a", "input", "A en", "new-n"));
        var other = List(FieldSet("a", "input", "A nb", "n"));
        var result = MatchedLists.Carry(Schema, Inputs, MatchedContext.Entry, before, after, other);
        Assert.Equal("new-n", (string?)Nested(Item(result.List, "a")!, "name"));
        Assert.Equal("A nb", (string?)Nested(Item(result.List, "a")!, "label"));
        // In the ordinary list, carry isn't applied; the texts and invariant values stay its own.
        var ordinaryOther = List(FieldSet("a", "input", "A nb", "n"));
        Assert.Equal("n", (string?)Nested(Item(ordinaryOther, "a")!, "name"));
    }

    [Fact]
    public void Which_entry_a_shared_component_refers_to_is_the_same_in_every_language()
    {
        static JsonObject SharedItem(string key, string type, string reference) => new() { ["key"] = key, ["type"] = type, ["ref"] = reference };
        var before = List(SharedItem("s1", "input", "11111111-1111-7111-8111-111111111111"));
        var after = List(SharedItem("s1", "input", "22222222-2222-7222-8222-222222222222"), SharedItem("s2", "input", "33333333-3333-7333-8333-333333333333"));
        var other = List(SharedItem("s1", "input", "11111111-1111-7111-8111-111111111111"));

        var result = Carry(before, after, other);

        Assert.Equal(["s1", "s2"], result.List.Select(i => (string?)i!["key"]));
        Assert.Equal("22222222-2222-7222-8222-222222222222", (string?)Item(result.List, "s1")!["ref"]);
        Assert.Equal("33333333-3333-7333-8333-333333333333", (string?)Item(result.List, "s2")!["ref"]);
        Assert.False(result.OtherLostTexts);
    }

    [Fact]
    public void An_added_item_keeps_the_other_languages_texts_when_same_key_and_type_is_already_there()
    {
        var before = List(FieldSet("a", "input", "A en", "n"));
        var after = List(FieldSet("a", "input", "A en", "n"), FieldSet("b", "input", "B en", "new-b"));
        var other = List(FieldSet("a", "input", "A nb", "n"), FieldSet("b", "input", "B nb", "old-b"));
        var result = Carry(before, after, other);
        var b = Item(result.List, "b")!;
        Assert.Equal("B nb", (string?)FieldsOf(b)["label"]);
        Assert.Equal("new-b", (string?)FieldsOf(b)["name"]);
        Assert.False(result.OtherLostTexts);
    }

    [Fact]
    public void Moving_a_nested_item_to_another_parent_keeps_its_texts_in_the_other_language()
    {
        var before = List(
            FieldSet("a", "input", "A en", "n", options: new JsonArray(Option("o1", "v1", "Text en"))),
            FieldSet("b", "input", "B en", "n"));
        var after = List(
            FieldSet("a", "input", "A en", "n"),
            FieldSet("b", "input", "B en", "n", options: new JsonArray(Option("o1", "v2", "Text en moved"))));
        var other = List(
            FieldSet("a", "input", "A nb", "n", options: new JsonArray(Option("o1", "v1", "Text nb"))),
            FieldSet("b", "input", "B nb", "n"));
        var result = Carry(before, after, other);
        Assert.Empty(FieldsOf(Item(result.List, "a")!)["options"]!.AsArray());
        var moved = Assert.Single(FieldsOf(Item(result.List, "b")!)["options"]!.AsArray())!;
        Assert.Equal(("v2", "Text nb"), ((string?)moved["fields"]!["value"], (string?)moved["fields"]!["text"]));
        Assert.False(result.OtherLostTexts);
    }

    [Fact]
    public void A_shared_item_at_the_writer_replacing_an_embedded_one_counts_the_lost_texts()
    {
        var before = List(new JsonObject { ["key"] = "a", ["type"] = "input", ["ref"] = "ref-a" });
        var after = List(new JsonObject { ["key"] = "a", ["type"] = "input", ["ref"] = "ref-a" });
        var other = List(FieldSet("a", "input", "A nb", "n"));
        var result = Carry(before, after, other);
        Assert.True(result.OtherLostTexts);
    }

    [Fact]
    public void SettleKeys_reuses_positional_keys_or_keeps_explicit_keys_and_warns_only_when_items_are_gone()
    {
        var old = new JsonArray(FieldSet("a", "input", "A", "n"), FieldSet("b", "input", "B", "n"));
        var positional = new JsonArray(
            new JsonObject { ["type"] = "input", ["fields"] = new JsonObject { ["label"] = "A", ["name"] = "n" } },
            new JsonObject { ["type"] = "input", ["fields"] = new JsonObject { ["label"] = "B", ["name"] = "n" } });
        var warnings = new List<WriteWarning>();
        Settle(old, positional, "/fields/inputs", warnings, new HashSet<string>());
        Assert.Equal(["a", "b"], positional.Select(i => (string?)i!["key"]));
        Assert.Contains(warnings, w => w.Code == "matchedListKeys");

        var addition = new JsonArray(FieldSet("a", "input", "A", "n"), new JsonObject { ["type"] = "input", ["fields"] = new JsonObject { ["label"] = "B", ["name"] = "n" } });
        warnings.Clear();
        Settle(new JsonArray(FieldSet("a", "input", "A", "n")), addition, "/fields/inputs", warnings, new HashSet<string>());
        Assert.Equal("a", (string?)addition[0]!["key"]);
        Assert.Null(addition[1]!["key"]);
        Assert.Empty(warnings);

        var replaced = new JsonArray(FieldSet("x", "input", "X", "n"), new JsonObject { ["type"] = "input", ["fields"] = new JsonObject { ["label"] = "Y", ["name"] = "n" } });
        warnings.Clear();
        Settle(old, replaced, "/fields/inputs", warnings, new HashSet<string>());
        Assert.Equal("x", (string?)replaced[0]!["key"]);
        Assert.Null(replaced[1]!["key"]);
        Assert.Contains(warnings, w => w.Code == "matchedListKeys");
    }

    [Fact]
    public void SettleKeys_warns_about_a_gone_key_only_when_it_is_nowhere_in_the_field_after_the_write()
    {
        static JsonObject KeylessOption(string value, string text) => new()
        {
            ["type"] = "option",
            ["fields"] = new JsonObject { ["value"] = value, ["text"] = text },
        };
        var old = List(FieldSet("a", "input", "A", "n", options: List(Option("p", "v1", "P"), Option("q", "v2", "Q"))),
            FieldSet("b", "input", "B", "n"));
        var moved = List(FieldSet("a", "input", "A", "n", options: List(KeylessOption("new", "New"))),
            FieldSet("b", "input", "B", "n", options: List(Option("p", "v1", "P moved"), Option("q", "v2", "Q moved"))));
        var warnings = new List<WriteWarning>();
        Settle(old, moved, "/fields/inputs", warnings, new HashSet<string> { "p", "q" },
            rootField: Inputs, wholePrevious: old, wholeNext: () => moved);
        Assert.DoesNotContain(warnings, w => w.Code == "matchedListKeys");

        var partly = List(FieldSet("a", "input", "A", "n", options: List(KeylessOption("new", "New"))),
            FieldSet("b", "input", "B", "n", options: List(Option("p", "v1", "P moved"))));
        Settle(old, partly, "/fields/inputs", warnings, new HashSet<string> { "p", "q" },
            rootField: Inputs, wholePrevious: old, wholeNext: () => partly);
        Assert.Contains(warnings, w => w.Code == "matchedListKeys");
    }

    [Fact]
    public void SettleKeys_reuses_nested_matched_keys_by_position_and_a_single_component_key_by_type()
    {
        var old = List(FieldSet("a", "input", "A", "n",
            options: List(Option("o1", "v1", "One"), Option("o2", "v2", "Two")),
            choices: List(Choice("c1", "cv1", "C1")),
            extra: Extra("e1", "Note", "code")));
        var next = List(new JsonObject
        {
            ["key"] = "a",
            ["type"] = "input",
            ["fields"] = new JsonObject
            {
                ["label"] = "A",
                ["name"] = "n",
                ["options"] = new JsonArray(
                    new JsonObject { ["type"] = "option", ["fields"] = new JsonObject { ["value"] = "v1", ["text"] = "One" } },
                    new JsonObject { ["type"] = "option", ["fields"] = new JsonObject { ["value"] = "v2", ["text"] = "Two" } }),
                ["choices"] = new JsonArray(new JsonObject { ["fields"] = new JsonObject { ["value"] = "cv1", ["text"] = "C1" } }),
                ["detail"] = null,
                ["extra"] = new JsonObject { ["type"] = "extra", ["fields"] = new JsonObject { ["code"] = "code", ["title"] = "Note" } },
                ["fixed"] = new JsonArray(),
                ["tree"] = null,
            },
        });
        var warnings = new List<WriteWarning>();
        Settle(old, next, "/fields/inputs", warnings, new HashSet<string>());
        var fields = next[0]!["fields"]!;
        Assert.Equal(["o1", "o2"], fields["options"]!.AsArray().Select(o => (string?)o!["key"]));
        Assert.Equal("c1", (string?)fields["choices"]![0]!["key"]);
        Assert.Equal("e1", (string?)fields["extra"]!["key"]);
        Assert.Equal(2, warnings.Count(w => w.Code == "matchedListKeys"));
    }

    [Fact]
    public void A_component_only_the_other_language_has_holding_a_list_loses_an_item_the_write_moves_elsewhere()
    {
        // The writer's outer list has c; the other language has c only inside a single component the writer doesn't
        // have. Carrying the move takes c out of that component's nested list, so the other language doesn't get it twice.
        var otherTree = Tree("t", "tree-code", "Tree", Tree("c", "child-code", "Child nb"));
        var before = List(FieldSet("a", "input", "A en", "n"), FieldSet("c", "input", "C en", "n-c"));
        var after = List(FieldSet("c", "input", "C en", "n-c"), FieldSet("a", "input", "A en", "n"));
        var other = List(FieldSet("a", "input", "A nb", "n", tree: otherTree));

        var result = Carry(before, after, other);

        Assert.Equal(["c", "a"], result.List.Select(i => (string?)i!["key"]));
        var a = Item(result.List, "a")!;
        var keptTree = Nested(a, "tree")!.AsObject();
        Assert.Empty(keptTree["fields"]!["children"]!.AsArray());
        var formType = Schema.FindType("form")!;
        Assert.Null(ComponentKeys.FindDuplicate(Schema, formType.Variant, new JsonObject { ["inputs"] = result.List }));
    }

    [Fact]
    public void Settling_a_replaced_item_keeps_its_nested_matched_keys_and_warns()
    {
        var old = List(FieldSet("a", "input", "A", "n",
            options: List(Option("o1", "v1", "One"), Option("o2", "v2", "Two"))));
        var replacement = new JsonObject
        {
            ["key"] = "a",
            ["type"] = "input",
            ["fields"] = new JsonObject
            {
                ["label"] = "A",
                ["name"] = "n",
                ["options"] = new JsonArray(
                    new JsonObject { ["type"] = "option", ["fields"] = new JsonObject { ["value"] = "v1", ["text"] = "One" } },
                    new JsonObject { ["type"] = "option", ["fields"] = new JsonObject { ["value"] = "v2", ["text"] = "Two" } }),
                ["choices"] = new JsonArray(),
                ["detail"] = null,
                ["extra"] = null,
                ["fixed"] = new JsonArray(),
                ["tree"] = null,
            },
        };
        var warnings = new List<WriteWarning>();
        new MatchedLists.KeySettlement(Schema, warnings, new HashSet<string>())
            .For(Inputs, old, () => new JsonArray(replacement.DeepClone()))
            .Settle(Inputs, MatchedContext.MatchedItem, old[0], replacement, "/fields/inputs/0", inheritUnmatched: true, replaceItem: true);
        Assert.Equal(["o1", "o2"], replacement["fields"]!["options"]!.AsArray().Select(o => (string?)o!["key"]));
        Assert.Contains(warnings, w => w.Code == "matchedListKeys");
    }

    [Fact]
    public void Drafts_Prepare_settles_nested_matched_keys_of_an_item_replaced_by_key()
    {
        var type = Schema.FindType("form")!;
        var snapshot = type.CreateDefaults();
        snapshot["inputs"] = List(FieldSet("a", "input", "A", "n",
            options: List(Option("o1", "v1", "One"), Option("o2", "v2", "Two"))));
        var replacement = new JsonObject
        {
            ["type"] = "input",
            ["fields"] = new JsonObject
            {
                ["label"] = "A edited",
                ["name"] = "n",
                ["options"] = new JsonArray(
                    new JsonObject { ["type"] = "option", ["fields"] = new JsonObject { ["value"] = "v1", ["text"] = "One edited" } },
                    new JsonObject { ["type"] = "option", ["fields"] = new JsonObject { ["value"] = "v2", ["text"] = "Two edited" } }),
            },
        };
        var normalizer = new ValueNormalizer(Schema);
        var prepared = Assert.Single(Drafts.Prepare(type, snapshot, new JsonObject { ["inputs[k:a]"] = replacement }, null, normalizer));
        Assert.Equal("inputs[k:a]", prepared.Path);
        var item = prepared.Value!.AsObject();
        Assert.Equal("a", (string?)item["key"]);
        Assert.Equal(["o1", "o2"], item["fields"]!["options"]!.AsArray().Select(o => (string?)o!["key"]));
        Assert.Contains(normalizer.Notes, w => w.Code == "matchedListKeys");
    }

    [Fact]
    public void SeedNewVariant_copies_each_matched_list_and_leaves_the_fields_the_write_gives()
    {
        var type = Schema.FindType("form")!;
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var id = Guid.NewGuid();
        var entry = new EntryRow(id, type.Key, "main", "active", now, Actor.System.ToRef(), 1);
        PartRow Row(string locale) => new(id, locale, null, null, null, 1, new JsonObject(), now, now);
        var invariant = new PartState(type.Invariant, Row(PartRow.Invariant), null, null);
        var source = new DraftRow(id, "en", null, 1,
            new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = List(FieldSet("a", "input", "A", "n")),
                ["ordinary"] = new JsonArray(),
                ["more"] = List(FieldSet("m", "input", "M", "n")),
            },
            null, ["title", "inputs", "ordinary", "more"], new JsonObject(), new JsonArray(), Actor.System.ToRef(), now);
        var en = new PartState(type.Variant, Row("en"), source, null);
        var loaded = new LoadedEntry(entry, type, invariant, new Dictionary<string, PartState>(StringComparer.Ordinal) { ["en"] = en }, null);
        var context = new MatchedWrites.Context(Schema, loaded, ResolvedTarget.Shared, null);

        var given = type.Variant.CreateDefaults();
        context.SeedNewVariant("nb", given, new JsonObject { ["inputs"] = new JsonArray() });
        Assert.Empty(given["inputs"]!.AsArray());
        Assert.Equal(["m"], given["more"]!.AsArray().Select(i => (string?)i!["key"]));

        var copied = type.Variant.CreateDefaults();
        context.SeedNewVariant("nb", copied);
        Assert.Equal(["a"], copied["inputs"]!.AsArray().Select(i => (string?)i!["key"]));
        Assert.Equal(["m"], copied["more"]!.AsArray().Select(i => (string?)i!["key"]));
    }

    [Fact]
    public void Writer_checkpoint_applies_only_to_the_variant_when_matched_texts_are_lost()
    {
        var type = Schema.FindType("form")!;
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var id = Guid.NewGuid();
        PartState State(bool invariant) => new(type.Part(invariant), new PartRow(id, invariant ? PartRow.Invariant : "nb", null, null, null, 1, new JsonObject(), now, now), null, null);
        var variantWrite = new DraftCompletion.PartWrite(State(invariant: false), new JsonObject(), [], []) { RowFields = [] };
        var invariantWrite = new DraftCompletion.PartWrite(State(invariant: true), new JsonObject(), [], []) { RowFields = [] };
        var before = new JsonObject();

        var lost = new MatchedWrites.CarryPlan([], true);
        var variant = lost.WriterCheckpoint(variantWrite, type.Part(invariant: false), before);
        Assert.True(variant.CheckpointBeforeRemoval);
        Assert.Same(before, variant.CheckpointBefore);
        var invariant = lost.WriterCheckpoint(invariantWrite, type.Part(invariant: true), before);
        Assert.False(invariant.CheckpointBeforeRemoval);
        Assert.Same(before, invariant.CheckpointBefore);

        var kept = new MatchedWrites.CarryPlan([], false);
        Assert.False(kept.WriterCheckpoint(variantWrite, type.Part(invariant: false), before).CheckpointBeforeRemoval);
    }

    [Fact]
    public void The_steps_grow_linearly_with_the_lists_size()
    {
        static JsonArray Items(int count, string prefix) => new([.. Enumerable.Range(0, count).Select(i => (JsonNode)FieldSet($"k{i}", "input", $"{prefix} {i}", $"n{i}"))]);
        long Steps(int count)
        {
            var before = Items(count, "en");
            var after = Items(count, "en"); // same keys, only invariant values of a few change
            var other = Items(count, "nb");
            for (var i = 0; i < count; i += 3)
            {
                after[i]!["fields"]!["name"] = "changed";
                after[i]!["fields"]!["label"] = "edited in en";
            }
            long steps = 0;
            var result = MatchedLists.Carry(Schema, Inputs, MatchedContext.Entry, before, after, other, () => steps++);
            Assert.True(result.Changed);
            return steps;
        }

        var small = Steps(2_000);
        var large = Steps(4_000);
        Assert.True(small > 2_000, $"only {small} steps for 2,000 items");
        Assert.True(large < small * 3, $"{small} steps for 2,000 items and {large} for 4,000: not linear");
    }

    [Fact]
    public async Task Long_lists_without_a_common_item_are_carried_in_linear_time()
    {
        static JsonArray Items(int count, string prefix) => new([.. Enumerable.Range(0, count).Select(i => (JsonNode)FieldSet($"{prefix}{i}", "input", $"{prefix} {i}", $"n{i}"))]);
        static long Steps(int count)
        {
            long steps = 0;
            var result = MatchedLists.Carry(Schema, Inputs, MatchedContext.Entry, null, Items(count, "en"), Items(count, "nb"), () => steps++);
            Assert.Equal(["en0", $"en{count - 1}", "nb0", $"nb{count - 1}"],
                new[] { 0, count - 1, count, (2 * count) - 1 }.Select(i => (string?)result.List[i]!["key"]));
            return steps;
        }

        // Looking for each item's neighbours from the start takes minutes at this size, and a publish holds its locks meanwhile.
        var cancel = TestContext.Current.CancellationToken;
        var small = await Task.Run(() => Steps(2_000), cancel).WaitAsync(TimeSpan.FromSeconds(20), cancel);
        var large = await Task.Run(() => Steps(4_000), cancel).WaitAsync(TimeSpan.FromSeconds(20), cancel);
        Assert.True(large < small * 3, $"{small} steps for 2,000 items and {large} for 4,000: not linear");
    }

    [Fact]
    public void Replacing_a_shared_component_reference_in_another_language_loses_its_texts()
    {
        var before = List(FieldSet("a", "input", "A en", "n", shared: SharedHero()));
        var after = List(FieldSet("a", "input", "A en", "n", shared: EmbeddedHero("Hero en")));
        var other = List(FieldSet("a", "input", "A nb", "n", shared: SharedHero()));

        var result = Carry(before, after, other);

        Assert.True(result.Changed);
        Assert.True(result.OtherLostTexts);
        Assert.Null(Nested(Item(result.List, "a")!, "shared")!["fields"]!["headline"]);
    }

    [Fact]
    public void Removing_a_whole_item_that_holds_only_a_shared_component_loses_no_texts()
    {
        var before = List(FieldSet("a", "input", null, "n", shared: SharedHero()));
        var other = List(FieldSet("a", "input", null, "n", shared: SharedHero()));

        var result = Carry(before, new JsonArray(), other);

        Assert.True(result.Changed);
        Assert.Empty(result.List);
        Assert.False(result.OtherLostTexts);
        Assert.False(result.WriterLostTexts);
    }

    [Fact]
    public void Restore_keeps_a_field_the_version_lacks_and_copies_values_that_are_not_objects()
    {
        var versionItem = FieldSet("a", "input", "Version", "n", options: List(Option("o1", "v1", "Version option")));
        var versionFields = versionItem["fields"]!.AsObject();
        versionFields.Remove("label");
        var current = List(FieldSet("a", "input", "Current", "n", options: List(Option("o1", "v1", "Current option"), Option("o2", "v2", "Added option"))),
            FieldSet("c", "input", "Added", "n-c"));
        var version = new JsonArray("version non-object", versionItem, new JsonObject { ["not"] = "an item" });
        current.Insert(0, "current non-object");

        var result = Restore(version, current);

        Assert.Equal("version non-object", (string?)result[0]);
        var restoredA = Item(result, "a")!;
        Assert.Equal("Current", (string?)Nested(restoredA, "label"));
        Assert.Equal(["o1", "o2"], Nested(restoredA, "options")!.AsArray().Select(o => (string?)o!["key"]));
        Assert.Contains(result.OfType<JsonObject>(), item => (string?)item["not"] == "an item");
        Assert.Equal("current non-object", (string?)result[3]);
        var addedC = Item(result, "c")!;
        Assert.Equal("Added", (string?)Nested(addedC, "label"));
    }

    [Fact]
    public void Restore_prunes_version_keys_from_components_and_objects_inside_an_added_item()
    {
        var versionItem = FieldSet("a", "input", "Version", "n", extra: Extra("x1", "code-1", "Extra version"));
        versionItem["fields"]!["bag"] = Bag("Bag version", Extra("x2", "code-2", "Bag extra version"));
        var draftItem = FieldSet("a", "input", "Draft", "n");
        var added = FieldSet("c", "input", "Added", "n-c", extra: Extra("x1", "code-1", "Extra added"));
        added["fields"]!["bag"] = Bag("Bag added", Extra("x2", "code-2", "Bag extra added"));
        var current = List(draftItem, added);

        var result = Restore(List(versionItem), current);

        var restoredA = Item(result, "a")!;
        Assert.Equal("x1", (string?)Nested(restoredA, "extra")!["key"]);
        Assert.Equal("Bag extra version", (string?)Nested(restoredA, "bag")!["extra"]!["fields"]!["title"]);
        var keptC = Item(result, "c")!;
        Assert.Equal("Added", (string?)Nested(keptC, "label"));
        Assert.Null(Nested(keptC, "extra"));
        Assert.Equal("Bag added", (string?)Nested(keptC, "bag")!["value"]);
        Assert.Null(Nested(keptC, "bag")!["extra"]);
        var formType = Schema.FindType("form")!;
        Assert.Null(ComponentKeys.FindDuplicate(Schema, formType.Variant, new JsonObject { ["inputs"] = result }));
    }

    [Fact]
    public void Restore_merges_a_single_component_and_a_plain_object_inside_a_restored_item()
    {
        var version = List(FieldSet("a", "input", "Version", "n", extra: Extra("x1", "code-1", "Extra version")));
        version[0]!["fields"]!["bag"] = Bag("Bag version", Extra("x2", "code-2", "Bag extra version"));
        var current = List(FieldSet("a", "input", "Current", "n", extra: Extra("x1", "code-changed", "Extra current")));
        current[0]!["fields"]!["bag"] = Bag("Bag current", Extra("x2", "code-changed", "Bag extra current"));

        var result = Restore(version, current);

        var restored = Item(result, "a")!;
        var extra = Nested(restored, "extra")!.AsObject();
        Assert.Equal("Extra version", (string?)extra["fields"]!["title"]);
        Assert.Equal("code-1", (string?)extra["fields"]!["code"]);
        var bag = Nested(restored, "bag")!.AsObject();
        Assert.Equal("Bag version", (string?)bag["value"]);
        Assert.Equal("Bag extra version", (string?)bag["extra"]!["fields"]!["title"]);
    }


    [Fact]
    public void An_option_moved_from_a_list_into_a_single_field_keeps_the_other_languages_text()
    {
        var moved = Option("o1", "value", "En text");
        var before = List(FieldSet("a", "input", "A en", "n", options: List(Option("o1", "value", "En text"))));
        var after = List(
            FieldSet("a", "input", "A en", "n"),
            FieldSet("b", "input", "B en", "n-b", options: List(Option("b", "value-b", null, child: moved))));
        var other = List(FieldSet("a", "input", "A nb", "n", options: List(Option("o1", "value", "Nb text"))));

        var result = Carry(before, after, other);

        var kept = Nested(Item(result.List, "b")!, "options")![0]!["fields"]!["child"]!.AsObject();
        Assert.Equal("o1", (string?)kept["key"]);
        Assert.Equal("Nb text", (string?)kept["fields"]!["text"]);
        Assert.False(result.OtherLostTexts);
        Assert.False(result.WriterLostTexts);
    }

    [Fact]
    public void An_extra_moved_from_one_item_to_a_new_item_keeps_the_other_languages_text()
    {
        var before = List(FieldSet("a", "input", "A en", "n", extra: Extra("x1", "code", "En note")));
        var after = List(FieldSet("a", "input", "A en", "n"), FieldSet("b", "input", "B en", "n-b", extra: Extra("x1", "code", "En note")));
        var other = List(FieldSet("a", "input", "A nb", "n", extra: Extra("x1", "code", "Nb note")));

        var result = Carry(before, after, other);

        var kept = Nested(Item(result.List, "b")!, "extra")!.AsObject();
        Assert.Equal("x1", (string?)kept["key"]);
        Assert.Equal("Nb note", (string?)kept["fields"]!["title"]);
        Assert.Null(Nested(Item(result.List, "a")!, "extra"));
        Assert.False(result.OtherLostTexts);
        Assert.False(result.WriterLostTexts);
    }

    [Fact]
    public void Restore_puts_c_back_in_the_single_field_and_d_in_the_list_with_its_added_child()
    {
        static JsonObject NestedOption(string key, string text, JsonObject? child = null, JsonArray? options = null)
        {
            var option = Option(key, key, text, child);
            option["fields"]!["options"] = options ?? new JsonArray();
            return option;
        }
        // In an option p: version has c in the single field and d in the options list; now d replaced c and has child m.
        var versionP = NestedOption("p", "P", NestedOption("c", "C"), List(NestedOption("d", "D")));
        var currentD = NestedOption("d", "D", options: List(NestedOption("m", "M")));
        var currentP = NestedOption("p", "P", currentD);
        var version = List(FieldSet("a", "input", "A", "n", options: List(versionP)));
        var current = List(FieldSet("a", "input", "A", "n", options: List(currentP)));

        var result = Restore(version, current);

        var p = Nested(Item(result, "a")!, "options")![0]!.AsObject();
        Assert.Equal("c", (string?)p["fields"]!["child"]!["key"]);
        var d = Assert.Single(p["fields"]!["options"]!.AsArray())!.AsObject();
        Assert.Equal("d", (string?)d["key"]);
        Assert.Equal("m", (string?)Assert.Single(d["fields"]!["options"]!.AsArray())!["key"]);
    }

    [Fact]
    public void A_key_moved_from_a_matched_list_into_an_invariant_list_loses_the_other_languages_text()
    {
        var before = List(FieldSet("a", "input", "A en", "n", choices: List(Choice("c1", "cv1", "C en"))));
        var after = List(FieldSet("a", "input", "A en", "n", @fixed: List(Choice("c1", "cv1", "C en"))));
        var other = List(FieldSet("a", "input", "A nb", "n", choices: List(Choice("c1", "cv1", "C nb"))));

        Assert.False(MatchedLists.FindLostTexts(Schema, Inputs, MatchedContext.Entry, before, after));
        Assert.True(MatchedLists.FindLostTexts(Schema, Inputs, MatchedContext.Entry, other, after));

        var result = Carry(before, after, other);

        Assert.False(result.WriterLostTexts);
        Assert.True(result.OtherLostTexts);
        var kept = Item(result.List, "a")!;
        Assert.Empty(Nested(kept, "choices")!.AsArray());
        var moved = Assert.Single(Nested(kept, "fixed")!.AsArray())!.AsObject();
        Assert.Equal("c1", (string?)moved["key"]);
        Assert.Equal("C en", (string?)moved["fields"]!["text"]);

        // The same text in the invariant list is the text the other language had, so nothing is lost.
        var same = List(FieldSet("a", "input", "A nb", "n", choices: List(Choice("c1", "cv1", "C en"))));
        var sameResult = Carry(before, after, same);
        Assert.False(sameResult.OtherLostTexts);
    }

    [Fact]
    public void A_key_moved_from_an_invariant_list_into_a_matched_list_loses_nothing()
    {
        var before = List(FieldSet("a", "input", "A en", "n", @fixed: List(Choice("c1", "cv1", "C en"))));
        var after = List(FieldSet("a", "input", "A en", "n", choices: List(Choice("c1", "cv1", "C en"))));
        var other = List(FieldSet("a", "input", "A nb", "n", @fixed: List(Choice("c1", "cv1", "C en"))));

        var result = Carry(before, after, other);

        Assert.False(result.WriterLostTexts);
        Assert.False(result.OtherLostTexts);
        var kept = Item(result.List, "a")!;
        Assert.Empty(Nested(kept, "fixed")!.AsArray());
        var moved = Assert.Single(Nested(kept, "choices")!.AsArray())!.AsObject();
        Assert.Equal("c1", (string?)moved["key"]);
    }

    [Fact]
    public void Restore_keeps_an_added_child_under_c_when_c_moves_between_single_fields()
    {
        static JsonObject NestedOption(string key, string text, JsonObject? child = null, JsonArray? options = null)
        {
            var option = Option(key, key, text, child);
            option["fields"]!["options"] = options ?? new JsonArray();
            return option;
        }
        var c = NestedOption("c", "C");
        var cWithChild = NestedOption("c", "C", options: List(NestedOption("m", "M")));
        var version = List(FieldSet("a", "input", "A", "n", options: List(
            NestedOption("p1", "P1", c),
            NestedOption("p2", "P2"))));
        var current = List(FieldSet("a", "input", "A", "n", options: List(
            NestedOption("p1", "P1"),
            NestedOption("p2", "P2", cWithChild))));

        var result = Restore(version, current);

        var p1 = Nested(Item(result, "a")!, "options")![0]!.AsObject();
        var restoredC = p1["fields"]!["child"]!.AsObject();
        Assert.Equal("c", (string?)restoredC["key"]);
        Assert.Equal("m", (string?)Assert.Single(restoredC["fields"]!["options"]!.AsArray())!["key"]);
        var p2 = Nested(Item(result, "a")!, "options")![1]!.AsObject();
        Assert.Null(p2["fields"]!["child"]);
    }

    [Fact]
    public void A_child_moved_out_of_an_option_into_a_matched_list_and_into_an_invariant_list_keeps_its_text()
    {
        var before = List(FieldSet("a", "input", "A en", "n",
            options: List(Option("k1", "v1", "K1", Option("k2", "v2", "K2 en")))));
        var after = List(FieldSet("a", "input", "A en", "n",
            options: List(Option("k2", "v2", "K2 en")),
            fixedOptions: List(Option("k1", "v1", "K1"))));
        var other = List(FieldSet("a", "input", "A nb", "n",
            options: List(Option("k1", "v1", "K1", Option("k2", "v2", "K2 nb")))));

        Assert.False(MatchedLists.FindLostTexts(Schema, Inputs, MatchedContext.Entry, before, after));
        var result = Carry(before, after, other);
        Assert.False(result.OtherLostTexts);
        var kept = Item(result.List, "a")!;
        Assert.Equal("K2 nb", (string?)Nested(kept, "options")![0]!["fields"]!["text"]);
    }

    [Fact]
    public void Merge_keeps_each_sides_items_and_takes_shared_changes()
    {
        var before = List(FieldSet("a", "input", "A en", "inv-a"));
        var shared = List(FieldSet("a", "input", "A en", "inv-a"), FieldSet("c", "input", "C en", "inv-c"));
        var changeset = List(FieldSet("a", "input", "A en", "inv-a"), FieldSet("b", "input", "B en", "inv-b"));

        var result = MatchedLists.Merge(Schema, Inputs, MatchedContext.Entry, before, shared, changeset);

        Assert.True(result.Changed);
        Assert.False(result.Replaced);
        Assert.Equal(["a", "b", "c"], result.List.Select(i => (string?)i!["key"]));
        Assert.Equal("B en", (string?)Nested(Item(result.List, "b")!, "label"));
        Assert.Equal("C en", (string?)Nested(Item(result.List, "c")!, "label"));

        // Shared removes an item the changeset never changed.
        var removed = MatchedLists.Merge(Schema, Inputs, MatchedContext.Entry, before, List(FieldSet("a", "input", "A en", "inv-a")), changeset);
        Assert.Equal(["a", "b"], removed.List.Select(i => (string?)i!["key"]));
        Assert.False(removed.Replaced);
    }

    [Fact]
    public void Merge_keeps_changeset_only_items_texts_and_lets_shared_win_a_changed_text()
    {
        var before = List(FieldSet("a", "input", "A en", "inv-a"));
        var shared = List(FieldSet("a", "input", "A shared", "inv-a"));
        var changeset = List(FieldSet("a", "input", "A changeset", "inv-a"), FieldSet("b", "input", "B changeset", "inv-b"));

        var result = MatchedLists.Merge(Schema, Inputs, MatchedContext.Entry, before, shared, changeset);

        Assert.True(result.Changed);
        Assert.True(result.Replaced);
        Assert.Equal(["a", "b"], result.List.Select(i => (string?)i!["key"]));
        Assert.Equal("A shared", (string?)Nested(Item(result.List, "a")!, "label"));
        Assert.Equal("B changeset", (string?)Nested(Item(result.List, "b")!, "label"));
    }

    [Fact]
    public void Merge_names_a_change_that_a_removal_on_the_other_side_meets()
    {
        var before = List(FieldSet("a", "input", "A", "inv-a"), FieldSet("b", "input", "B", "inv-b"));
        var removed = List(FieldSet("a", "input", "A", "inv-a"));
        var changed = List(FieldSet("a", "input", "A", "inv-a"), FieldSet("b", "input", "B typed", "inv-b"));

        // The shared draft wins both ways: its removal stands, and so does its change.
        var typed = MatchedLists.Merge(Schema, Inputs, MatchedContext.Entry, before, removed, changed);
        Assert.Equal(["a"], typed.List.Select(i => (string?)i!["key"]));
        Assert.True(typed.Replaced);
        var kept = MatchedLists.Merge(Schema, Inputs, MatchedContext.Entry, before, changed, removed);
        Assert.Equal(["a", "b"], kept.List.Select(i => (string?)i!["key"]));
        Assert.True(kept.Replaced);

        // A removal of an item the other side left alone replaces nothing.
        Assert.False(MatchedLists.Merge(Schema, Inputs, MatchedContext.Entry, before, removed, before).Replaced);
        Assert.False(MatchedLists.Merge(Schema, Inputs, MatchedContext.Entry, before, before, removed).Replaced);
    }

    [Fact]
    public void Merge_without_texts_brings_back_a_removed_item_only_for_another_change()
    {
        static JsonArray Form(string? name, string? text, JsonArray? options = null, JsonObject? extra = null) => List(
            FieldSet("a", "input", text, name, options: options ?? List(WithOptions("o1", text)), extra: extra ?? Extra("e1", "code", text)));
        static JsonObject WithOptions(string key, string? text)
        {
            var option = Option(key, "v", text);
            option["fields"]!["options"] = new JsonArray();
            return option;
        }
        var before = Form("n", null);
        var texts = Form("n", "de");
        JsonArray Merged(JsonArray shared, JsonArray changeset, bool ignoreTexts) =>
            MatchedLists.Merge(Schema, Inputs, MatchedContext.Entry, before, shared, changeset, ignoreTexts).List;

        // A whole item, a nested item and a single component.
        Assert.Empty(Merged(texts, [], ignoreTexts: true));
        Assert.Single(Merged(texts, [], ignoreTexts: false));
        Assert.Equal("changed", (string?)Nested(Item(Merged(Form("changed", "de"), [], ignoreTexts: true), "a")!, "name"));
        var without = Form("n", "de", options: []);
        without[0]!["fields"]!["extra"] = null;
        var kept = Item(Merged(texts, without, ignoreTexts: true), "a")!;
        Assert.Empty(Nested(kept, "options")!.AsArray());
        Assert.Null(Nested(kept, "extra"));

        // An item both have still takes the shared text.
        Assert.Equal("de", (string?)Nested(Item(Merged(texts, Form("n", "cs"), ignoreTexts: true), "a")!, "label"));
    }

    [Fact]
    public void Merge_never_holds_a_nested_item_twice()
    {
        static JsonArray Form(string holder, string text) => List([.. new[] { "a", "b", "c" }
            .Select(k => FieldSet(k, "input", k, "inv-" + k, options: k == holder ? List(Option("o1", "v", text)) : null))]);
        var before = Form("a", "O");

        // Moved to different places, and moved in the changeset while the shared draft changed its text.
        foreach (var shared in new[] { Form("c", "O"), Form("a", "O shared") })
        {
            var result = MatchedLists.Merge(Schema, Inputs, MatchedContext.Entry, before, shared, Form("b", "O"));
            Assert.True(JsonNode.DeepEquals(shared, result.List));
            Assert.True(result.Replaced);
        }

        // Moved in the shared draft only: it moves, and nothing is replaced.
        var moved = MatchedLists.Merge(Schema, Inputs, MatchedContext.Entry, before, Form("c", "O"), before);
        Assert.True(JsonNode.DeepEquals(Form("c", "O"), moved.List));
        Assert.False(moved.Replaced);
    }

    [Fact]
    public void Merge_does_not_mix_the_fields_of_two_single_components()
    {
        var before = List(FieldSet("a", "input", "A", "inv-a", extra: Extra("e1", "code", "Old")));
        var shared = List(FieldSet("a", "input", "A", "inv-a", extra: Extra("e1", "code-shared", "Old")));
        var changeset = List(FieldSet("a", "input", "A", "inv-a", extra: Extra("e2", "code", "New")));

        var result = MatchedLists.Merge(Schema, Inputs, MatchedContext.Entry, before, shared, changeset);

        Assert.True(JsonNode.DeepEquals(shared, result.List));
        Assert.True(result.Replaced);
    }

    [Fact]
    public void Moving_an_object_into_an_invariant_list_loses_an_unknown_field()
    {
        var beforeChoice = Choice("c1", "cv1", "C en");
        var before = List(FieldSet("a", "input", "A en", "n", choices: List(beforeChoice)));
        var after = List(FieldSet("a", "input", "A en", "n", @fixed: List(Choice("c1", "cv1", "C en"))));
        var otherChoice = Choice("c1", "cv1", "C en");
        otherChoice["fields"]!["obsolete"] = "stored value";
        var other = List(FieldSet("a", "input", "A nb", "n", choices: List(otherChoice)));

        Assert.False(MatchedLists.FindLostTexts(Schema, Inputs, MatchedContext.Entry, before, after));
        Assert.True(MatchedLists.FindLostTexts(Schema, Inputs, MatchedContext.Entry, other, after));
        var result = Carry(before, after, other);
        Assert.True(result.OtherLostTexts);
    }

    [Fact]
    public void Align_keeps_the_chosen_languages_items_first_and_each_languages_texts()
    {
        var en = List(FieldSet("a", "input", "A en", "name-a-en"), FieldSet("b", "input", "B en", "name-b-en"));
        var nb = List(FieldSet("b", "input", "B nb", "name-b-nb"), FieldSet("c", "input", "C nb", "name-c-nb"));

        var result = MatchedLists.Align(Schema, Inputs, MatchedContext.Entry, "nb", [("en", en), ("nb", nb)]);

        Assert.Equal(2, result.Count);
        var enAligned = result.Single(a => a.Locale == "en");
        var nbAligned = result.Single(a => a.Locale == "nb");
        Assert.Equal(["b", "c", "a"], enAligned.List.Select(i => (string?)i!["key"]));
        Assert.Equal(["b", "c", "a"], nbAligned.List.Select(i => (string?)i!["key"]));
        Assert.Equal("B en", (string?)Nested(Item(enAligned.List, "b")!, "label"));
        Assert.Equal("A en", (string?)Nested(Item(enAligned.List, "a")!, "label"));
        Assert.Null((string?)Nested(Item(enAligned.List, "c")!, "label"));
        Assert.Equal("B nb", (string?)Nested(Item(nbAligned.List, "b")!, "label"));
        Assert.Equal("C nb", (string?)Nested(Item(nbAligned.List, "c")!, "label"));
        Assert.Null((string?)Nested(Item(nbAligned.List, "a")!, "label"));
        // Invariant values follow the chosen language, or the first language holding an item only others have.
        Assert.Equal("name-b-nb", (string?)Nested(Item(enAligned.List, "b")!, "name"));
        Assert.Equal("name-c-nb", (string?)Nested(Item(enAligned.List, "c")!, "name"));
        Assert.Equal("name-a-en", (string?)Nested(Item(nbAligned.List, "a")!, "name"));
        Assert.False(enAligned.LostTexts);
        Assert.False(nbAligned.LostTexts);
        Assert.True(enAligned.LostInvariantValues);
        Assert.False(nbAligned.LostInvariantValues);
        Assert.True(enAligned.Changed);
        Assert.True(nbAligned.Changed);
    }

    [Fact]
    public void Align_with_no_shared_keys_puts_each_languages_items_after_the_chosen_languages()
    {
        var en = List(FieldSet("a", "input", "A en", "name-a-en"), FieldSet("b", "input", "B en", "name-b-en"));
        var nb = List(FieldSet("c", "input", "C nb", "name-c-nb"), FieldSet("d", "input", "D nb", "name-d-nb"));

        var result = MatchedLists.Align(Schema, Inputs, MatchedContext.Entry, "en", [("en", en), ("nb", nb)]);

        var enAligned = result.Single(a => a.Locale == "en");
        var nbAligned = result.Single(a => a.Locale == "nb");
        Assert.Equal(["a", "b", "c", "d"], enAligned.List.Select(i => (string?)i!["key"]));
        Assert.Equal(["a", "b", "c", "d"], nbAligned.List.Select(i => (string?)i!["key"]));
        Assert.Equal("A en", (string?)Nested(Item(enAligned.List, "a")!, "label"));
        Assert.Equal("B en", (string?)Nested(Item(enAligned.List, "b")!, "label"));
        Assert.Null((string?)Nested(Item(enAligned.List, "c")!, "label"));
        Assert.Equal("C nb", (string?)Nested(Item(nbAligned.List, "c")!, "label"));
        Assert.Equal("D nb", (string?)Nested(Item(nbAligned.List, "d")!, "label"));
        Assert.Null((string?)Nested(Item(nbAligned.List, "a")!, "label"));
        Assert.Equal("name-c-nb", (string?)Nested(Item(enAligned.List, "c")!, "name"));
        Assert.Equal("name-a-en", (string?)Nested(Item(nbAligned.List, "a")!, "name"));
        Assert.False(enAligned.LostTexts);
        Assert.False(nbAligned.LostTexts);
        Assert.False(enAligned.LostInvariantValues);
        Assert.False(nbAligned.LostInvariantValues);
    }

    [Fact]
    public void Align_treats_an_unmarked_localized_component_list_as_matched()
    {
        var ordinary = Schema.FindType("form")!.FindField("ordinary")!;
        Assert.False(ordinary.IsMatchedList(MatchedContext.Entry));
        var en = List(FieldSet("a", "input", "A en", "inv-en", options: List(Option("o1", "v", "Option en"))));
        var nb = List(FieldSet("a", "input", "A nb", "inv-nb"), FieldSet("b", "input", "B nb", "inv-b-nb"));

        var result = MatchedLists.Align(Schema, ordinary, MatchedContext.Entry, "en", [("en", en), ("nb", nb)]);

        var enAligned = result.Single(a => a.Locale == "en");
        var nbAligned = result.Single(a => a.Locale == "nb");
        Assert.Equal(["a", "b"], enAligned.List.Select(i => (string?)i!["key"]));
        Assert.Equal(["a", "b"], nbAligned.List.Select(i => (string?)i!["key"]));
        Assert.Equal("A en", (string?)Nested(Item(enAligned.List, "a")!, "label"));
        Assert.Null((string?)Nested(Item(enAligned.List, "b")!, "label"));
        Assert.Equal("inv-en", (string?)Nested(Item(enAligned.List, "a")!, "name"));
        Assert.Equal("inv-b-nb", (string?)Nested(Item(enAligned.List, "b")!, "name"));
        Assert.Equal("A nb", (string?)Nested(Item(nbAligned.List, "a")!, "label"));
        Assert.Equal("inv-en", (string?)Nested(Item(nbAligned.List, "a")!, "name"));
        Assert.Equal("B nb", (string?)Nested(Item(nbAligned.List, "b")!, "label"));
        Assert.True(enAligned.Changed);
        Assert.True(nbAligned.Changed);
        Assert.False(enAligned.LostInvariantValues);
        Assert.True(nbAligned.LostInvariantValues);
        Assert.True(MatchedLists.Aligned(Schema, ordinary, MatchedContext.Entry, enAligned.List, nbAligned.List));
    }

    [Fact]
    public void Aligned_reads_a_missing_invariant_field_as_its_default()
    {
        var written = List(FieldSet("a", "input", "A", null));
        var older = (JsonObject)written[0]!.DeepClone();
        FieldsOf(older).Remove("name");

        Assert.True(MatchedLists.Aligned(Schema, Inputs, MatchedContext.Entry, written, List(older)));
    }
}
