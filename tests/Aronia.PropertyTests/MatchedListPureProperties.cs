using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Schema;
using CsCheck;

namespace Aronia.PropertyTests;

/// <summary>
/// Random trees of matched-list items with nested matched lists, single components, shared references and plain objects
/// in three languages, with random edits, moves between containers and fields, paths together with whole lists, carry
/// and restore. Checks key order, text preservation, exact lost texts and that restore keeps added nodes.
/// </summary>
public sealed class MatchedListPureProperties
{
    private static readonly ContentSchema Schema = ContentSchema.Parse("""
        {
          "formatVersion": 1,
          "hash": "sha256:matched-pure",
          "sites": [ { "id": "main", "locales": ["en", "nb", "de"], "defaultLocale": "en", "urlStrategy": "localePrefix" } ],
          "types": [
            {
              "key": "form", "name": "Form", "kind": "entry", "localized": true, "titleField": "title", "route": null,
              "fields": [
                { "key": "title", "kind": "text", "format": null, "required": false, "nullable": true, "localized": true, "default": null, "constraints": {}, "builtIn": false },
                { "key": "inputs", "kind": "components", "format": null, "required": false, "nullable": false, "localized": true, "matched": true, "default": [], "constraints": {}, "builtIn": false, "components": ["input"] }
              ]
            },
            {
              "key": "input", "name": "Input", "kind": "component", "localized": false, "titleField": null, "route": null, "standalone": false,
              "fields": [
                { "key": "label", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "name", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "matchedInvariant": true, "default": null, "constraints": {}, "builtIn": false },
                { "key": "options", "kind": "components", "format": null, "required": false, "nullable": false, "localized": false, "default": [], "constraints": {}, "builtIn": false, "components": ["option"] },
                { "key": "choices", "kind": "objects", "format": null, "required": false, "nullable": false, "localized": false, "default": [], "constraints": {}, "builtIn": false, "object": "choice" },
                { "key": "fixed", "kind": "objects", "format": null, "required": false, "nullable": false, "localized": false, "matchedInvariant": true, "default": [], "constraints": {}, "builtIn": false, "object": "choice" },
                { "key": "detail", "kind": "object", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "object": "choice" },
                { "key": "extra", "kind": "component", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "components": ["extra"] },
                { "key": "shared", "kind": "component", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "components": ["hero"] }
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
                { "key": "note", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "code", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "matchedInvariant": true, "default": null, "constraints": {}, "builtIn": false }
              ]
            },
            {
              "key": "hero", "name": "Hero", "kind": "component", "localized": false, "titleField": "headline", "route": null, "standalone": true,
              "fields": [
                { "key": "headline", "kind": "text", "format": null, "required": true, "nullable": false, "localized": true, "default": null, "constraints": {}, "builtIn": false }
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
            }
          ]
        }
        """);

    private static readonly FieldSchema Field = Schema.FindType("form")!.FindField("inputs")!;
    private static readonly string[] Languages = ["en", "nb", "de"];

    private static string? SeedValue =>
        Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED");

    private static long Iterations =>
        long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? n : 1200;

    [Fact]
    public void Random_carry_and_restore_keep_keys_texts_losses_and_added_nodes()
    {
        Gen.Int[0, int.MaxValue].Sample(seed => RunCase(seed),
            seed: SeedValue, iter: Iterations, threads: 1, print: seed => $"ARONIA_PROPERTY_SEED={seed}");
    }

    [Fact]
    public void A_moved_option_into_a_new_single_field_keeps_the_other_languages_text()
    {
        var before = new JsonArray(Input("a", "A", "n", options: new JsonArray(Option("o1", "v", "Opt en"))));
        var after = new JsonArray(Input("a", "A", "n", options: new JsonArray(Option("b", "vb", null, child: Option("o1", "v", "Opt en moved")))));
        var other = new JsonArray(Input("a", "A", "n", options: new JsonArray(Option("o1", "v", "Opt nb"))));
        CheckCarry(before, after, other);
    }

    [Fact]
    public void An_extra_moved_to_a_new_item_keeps_the_other_languages_text()
    {
        var before = new JsonArray(Input("a", "A", "n", extra: Extra("e1", "Note en", "code")));
        var after = new JsonArray(Input("a", "A", "n"), Input("b", "B", "nb", extra: Extra("e1", "Note en", "code")));
        var other = new JsonArray(Input("a", "A", "n", extra: Extra("e1", "Note nb", "code")));
        CheckCarry(before, after, other);
    }

    [Fact]
    public void Restore_keeps_c_in_the_single_field_and_d_plus_m_in_the_list()
    {
        var version = new JsonArray(Input("a", "A", "n", options: new JsonArray(
            Option("p", "vp", "P", child: Option("c", "vc", "C"), options: new JsonArray(Option("d", "vd", "D"))))));
        var current = new JsonArray(Input("a", "A", "n", options: new JsonArray(
            Option("p", "vp", "P", child: Option("d", "vd", "D", options: new JsonArray(Option("m", "vm", "M")))))));
        CheckRestore(version, current);
    }

    [Fact]
    public void Restore_keeps_an_added_child_under_c_when_c_moves_between_single_fields()
    {
        var version = new JsonArray(Input("a", "A", "n", options: new JsonArray(
            Option("p1", "v1", "P1", child: Option("c", "vc", "C")),
            Option("p2", "v2", "P2"))));
        var current = new JsonArray(Input("a", "A", "n", options: new JsonArray(
            Option("p1", "v1", "P1"),
            Option("p2", "v2", "P2", child: Option("c", "vc", "C", child: Option("m", "vm", "M"))))));
        CheckRestore(version, current);
    }

    /// <summary>
    /// Languages that each hold items the others lack, at any place and level. The checks are the rules, not the way the core
    /// finds a place: the writer's order holds in every language, nobody's items change places unless the writer moved one,
    /// languages that were alike stay alike, and carrying the same change again changes nothing.
    /// </summary>
    [Fact]
    public void Items_only_one_language_has_keep_their_place_when_another_is_carried_to_it()
    {
        Gen.Int[0, int.MaxValue].Sample(seed => RunOwnItemsCase(seed),
            seed: SeedValue, iter: Iterations, threads: 1, print: seed => $"ARONIA_PROPERTY_SEED={seed}");
    }

    private static void RunOwnItemsCase(int seed)
    {
        var rng = new Random(seed);
        var key = 0;
        var text = 0;
        var invariant = 0;
        var before = new JsonArray([.. Enumerable.Range(0, rng.Next(0, 4)).Select(_ => MakeInput(rng, ref key, ref invariant, depth: 2))]);
        var other = (JsonArray)before.DeepClone();
        var after = (JsonArray)before.DeepClone();
        for (var i = rng.Next(1, 5); i > 0; i--)
        {
            ApplyEdit(other, rng, ref key, ref text, ref invariant, "nb");
        }
        for (var i = rng.Next(1, 4); i > 0; i--)
        {
            ApplyEdit(after, rng, ref key, ref text, ref invariant, "en");
        }
        // A language published for the first time has no list before.
        var old = rng.Next(3) == 0 ? [] : before;
        try
        {
            var carried = MatchedLists.Carry(Schema, Field, MatchedContext.Entry, old, after, other).List;
            var (writerLists, otherLists, resultLists) = (Orders(after), Orders(other), Orders(carried));
            foreach (var (place, keys) in writerLists)
            {
                if (!resultLists[place].Where(keys.Contains).SequenceEqual(keys))
                {
                    throw new PropertyFailure($"{place}: the writer's order [{string.Join(", ", keys)}] became [{string.Join(", ", resultLists[place])}]");
                }
            }
            foreach (var (place, keys) in otherLists)
            {
                if (!resultLists.TryGetValue(place, out var now))
                {
                    continue;
                }
                var writer = writerLists.GetValueOrDefault(place) ?? [];
                var both = keys.Where(writer.Contains).ToList();
                if (writer.Where(keys.Contains).SequenceEqual(both) && !now.Where(keys.Contains).SequenceEqual(keys.Where(now.Contains)))
                {
                    throw new PropertyFailure($"{place}: [{string.Join(", ", keys)}] became [{string.Join(", ", now)}], and the writer, with [{string.Join(", ", writer)}], moved nothing");
                }
                // Where the writer moved an item, one that only this language has stays before the next item both have.
                foreach (var own in now.Where(k => keys.Contains(k) && !writer.Contains(k)))
                {
                    var next = keys.Skip(keys.IndexOf(own)).FirstOrDefault(both.Contains);
                    if (next is not null && now.IndexOf(own) > now.IndexOf(next))
                    {
                        throw new PropertyFailure($"{place}: '{own}' stood before '{next}' in [{string.Join(", ", keys)}] and after it in [{string.Join(", ", now)}]; the writer has [{string.Join(", ", writer)}]");
                    }
                }
            }
            var again = MatchedLists.Carry(Schema, Field, MatchedContext.Entry, old, after, carried);
            if (again.Changed)
            {
                throw new PropertyFailure($"carrying again changed {carried.ToJsonString()} to {again.List.ToJsonString()}");
            }
            var alike = (JsonArray)other.DeepClone();
            FillTexts(alike, rng, ref text, "de");
            var third = MatchedLists.Carry(Schema, Field, MatchedContext.Entry, old, after, alike).List;
            if (StripTexts(third) != StripTexts(carried))
            {
                throw new PropertyFailure($"two languages that were alike differ: {StripTexts(carried)} and {StripTexts(third)}");
            }
        }
        catch (Exception ex)
        {
            throw new PropertyFailure($"seed {seed}: {ex.Message}\nold: {old.ToJsonString()}\nafter: {after.ToJsonString()}\nother: {other.ToJsonString()}", ex);
        }
    }

    /// <summary>The keys of every matched list, in order, by the item that holds the list.</summary>
    private static Dictionary<string, List<string>> Orders(JsonArray root)
    {
        static List<string> KeysOf(JsonArray list) => [.. list.Select(i => (string)i!["key"]!)];
        var orders = new Dictionary<string, List<string>>(StringComparer.Ordinal) { ["inputs"] = KeysOf(root) };
        foreach (var (key, node) in Keyed(root))
        {
            foreach (var name in new[] { "options", "choices" })
            {
                if (node["fields"]?[name] is JsonArray list)
                {
                    orders[$"{key}.{name}"] = KeysOf(list);
                }
            }
        }
        return orders;
    }

    private static void RunCase(int seed)
    {
        var rng = new Random(seed);
        var key = 0;
        var text = 0;
        var invariant = 0;
        var skeleton = new JsonArray([.. Enumerable.Range(0, rng.Next(1, 4)).Select(_ => MakeInput(rng, ref key, ref invariant, depth: 2))]);
        var trees = Languages.Select(locale =>
        {
            var tree = (JsonArray)skeleton.DeepClone();
            FillTexts(tree, rng, ref text, locale);
            return tree;
        }).ToArray();
        try
        {
            for (var round = 0; round < 4; round++)
            {
                var writer = rng.Next(Languages.Length);
                var before = trees[writer];
                var after = (JsonArray)before.DeepClone();
                ApplyEdit(after, rng, ref key, ref text, ref invariant, Languages[writer]);
                var writerKeys = Keys(after);
                if (writerKeys.Count != writerKeys.Distinct(StringComparer.Ordinal).Count())
                {
                    throw new PropertyFailure($"the edit repeated a key: {string.Join(", ", writerKeys)}");
                }
                for (var other = 0; other < trees.Length; other++)
                {
                    if (other == writer) continue;
                    trees[other] = CheckCarry(before, after, trees[other]);
                }
                trees[writer] = after;
            }
            var restoreLocale = rng.Next(Languages.Length);
            var current = trees[restoreLocale];
            var version = (JsonArray)current.DeepClone();
            ApplyEdit(version, rng, ref key, ref text, ref invariant, "ver");
            if (rng.Next(2) == 0)
            {
                ApplyEdit(version, rng, ref key, ref text, ref invariant, "ver");
            }
            CheckRestore(version, current);
        }
        catch (Exception ex)
        {
            throw new PropertyFailure($"seed {seed}: {ex.Message}\ninitial: {skeleton.ToJsonString()}", ex);
        }
    }

    private static JsonArray CheckCarry(JsonArray before, JsonArray after, JsonArray other)
    {
        var carried = MatchedLists.Carry(Schema, Field, MatchedContext.Entry, before, after, other);
        var strippedAfter = StripTexts(after);
        var strippedResult = StripTexts(carried.List);
        if (!JsonNode.DeepEquals(strippedAfter, strippedResult))
        {
            throw new PropertyFailure($"carry shape differs\nwriter after: {strippedAfter}\nresult: {strippedResult}");
        }
        var keys = Keys(carried.List);
        if (keys.Count != keys.Distinct(StringComparer.Ordinal).Count())
        {
            throw new PropertyFailure($"carry repeated a key: {string.Join(", ", keys)}\nresult: {carried.List.ToJsonString()}");
        }
        CheckCarriedTexts(carried.List, other);
        var writerAny = ExpectedWriterLoss(before, after, out var writerTexts);
        if (carried.WriterLostTexts != writerAny)
        {
            throw new PropertyFailure($"writer lost texts [{string.Join(", ", writerTexts)}]; reported {carried.WriterLostTexts}");
        }
        var otherAny = expectedLoss(other, carried.List, out var otherTexts);
        if (carried.OtherLostTexts != otherAny)
        {
            throw new PropertyFailure($"other lost texts [{string.Join(", ", otherTexts)}]; reported {carried.OtherLostTexts}");
        }
        if (FindLost(before, after) != writerAny)
        {
            throw new PropertyFailure($"writer lost texts [{string.Join(", ", writerTexts)}]; reported {FindLost(before, after)}");
        }
        if (FindLost(other, carried.List) != otherAny)
        {
            throw new PropertyFailure($"other lost texts [{string.Join(", ", otherTexts)}]; reported {FindLost(other, carried.List)}");
        }
        return carried.List;
    }

    private static bool FindLost(JsonArray before, JsonArray after) =>
        MatchedLists.FindLostTexts(Schema, Field, MatchedContext.Entry, before, after);

    private static void CheckCarriedTexts(JsonArray result, JsonArray other)
    {
        var otherNodes = Keyed(other).ToDictionary(p => p.Key, p => p.Node, StringComparer.Ordinal);
        var invariant = InvariantKeys(result);
        foreach (var (key, node) in Keyed(result))
        {
            if (invariant.Contains(key)) continue;
            var kind = KindOf(node);
            var hasPair = otherNodes.TryGetValue(key, out var prior) && Compatible(kind, node, prior);
            if (hasPair)
            {
                foreach (var (field, text) in LanguageTexts(kind, node))
                {
                    var expected = LanguageTexts(kind, prior!).FirstOrDefault(p => p.Field == field).Text;
                    if (text != expected)
                    {
                        throw new PropertyFailure($"key '{key}' ({kind}) {field} is '{text ?? "null"}', expected '{expected ?? "null"}'");
                    }
                }
                if (kind == "input" && node["fields"]!["detail"] is JsonObject detail)
                {
                    var beforeDetail = prior!["fields"]!["detail"] as JsonObject;
                    var expectedDetailText = (string?)beforeDetail?["text"];
                    if ((string?)detail["text"] != expectedDetailText)
                    {
                        throw new PropertyFailure($"key '{key}' detail text is '{detail["text"]}', expected '{expectedDetailText}'");
                    }
                }
            }
            else
            {
                foreach (var (field, text) in LanguageTexts(kind, node))
                {
                    if (text is not null)
                    {
                        throw new PropertyFailure($"new key '{key}' ({kind}) has {field}='{text}'");
                    }
                }
                if (kind == "input" && node["fields"]!["detail"] is JsonObject detail && detail["text"] is not null)
                {
                    throw new PropertyFailure($"new key '{key}' detail text is '{detail["text"]}'");
                }
            }
        }
    }

    private static void CheckRestore(JsonArray version, JsonArray current)
    {
        var restored = MatchedLists.Restore(Schema, Field, MatchedContext.Entry, version, current);
        var keys = Keys(restored);
        if (keys.Count != keys.Distinct(StringComparer.Ordinal).Count())
        {
            throw new PropertyFailure($"restore repeated a key: {string.Join(", ", keys)}\nrestored: {restored.ToJsonString()}");
        }
        var resultNodes = Keyed(restored).ToDictionary(p => p.Key, p => p.Node, StringComparer.Ordinal);
        var versionNodes = Keyed(version).ToDictionary(p => p.Key, p => p.Node, StringComparer.Ordinal);
        var versionKeys = versionNodes.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var (key, node) in versionNodes)
        {
            if (!resultNodes.TryGetValue(key, out var got))
            {
                throw new PropertyFailure($"restore dropped version key '{key}'");
            }
            if (!Compatible(KindOf(node), node, got) || DirectPart(KindOf(node), node).ToJsonString() != DirectPart(KindOf(node), got).ToJsonString())
            {
                throw new PropertyFailure($"restore changed version key '{key}': expected {DirectPart(KindOf(node), node).ToJsonString()}, got {DirectPart(KindOf(node), got).ToJsonString()}");
            }
        }
        var expectedAdded = new HashSet<string>(StringComparer.Ordinal);
        WalkCurrent(current, [], versionNodes, versionKeys, expectedAdded);
        var expectedKeys = new HashSet<string>(versionKeys, StringComparer.Ordinal);
        expectedKeys.UnionWith(expectedAdded);
        if (!expectedKeys.SetEquals(resultNodes.Keys))
        {
            throw new PropertyFailure($"restore keys differ: expected added [{string.Join(", ", expectedAdded.Order())}], got [{string.Join(", ", resultNodes.Keys.Where(k => !versionKeys.Contains(k)).Order())}]");
        }
        var currentNodes = Keyed(current).ToDictionary(p => p.Key, p => p.Node, StringComparer.Ordinal);
        foreach (var key in expectedAdded)
        {
            var expected = DirectPart(KindOf(currentNodes[key]), currentNodes[key]).ToJsonString();
            var got = DirectPart(KindOf(resultNodes[key]), resultNodes[key]).ToJsonString();
            if (expected != got)
            {
                throw new PropertyFailure($"restore changed added key '{key}': expected {expected}, got {got}");
            }
        }
    }

    private static void WalkCurrent(JsonArray current, List<string> parentChain, Dictionary<string, JsonObject> versionNodes,
        HashSet<string> versionKeys, HashSet<string> kept)
    {
        foreach (var item in current.OfType<JsonObject>())
        {
            VisitNode(item, parentVersion: null, parentAddedKept: true, atRoot: true, versionNodes, versionKeys, kept);
        }
        // An added node whose container is a version key also stays when its current ancestor was dropped: restore
        // finds the container by key in the restored tree, not by its dropped parent.
        foreach (var (key, node) in Keyed(current))
        {
            if (versionKeys.Contains(key) && versionNodes.TryGetValue(key, out var versionNode) &&
                Compatible(KindOf(node), node, versionNode))
            {
                VisitChildren(node, versionNode, parentAddedKept: true, versionNodes, versionKeys, kept);
            }
        }
    }

    private static void VisitNode(JsonObject node, JsonObject? parentVersion, bool parentAddedKept, bool atRoot,
        Dictionary<string, JsonObject> versionNodes, HashSet<string> versionKeys, HashSet<string> kept)
    {
        var key = (string?)node["key"] ?? "";
        var kind = KindOf(node);
        var inVersion = versionKeys.Contains(key);
        if (inVersion)
        {
            var versionNode = versionNodes[key];
            if (!Compatible(kind, node, versionNode))
            {
                return;
            }
            // A version key's current descendants can still have added nodes; they follow the restored version node.
            VisitChildren(node, versionNode, parentAddedKept: true, versionNodes, versionKeys, kept);
            return;
        }
        var containerOk = atRoot || parentAddedKept;
        if (parentVersion is not null)
        {
            containerOk = true;
        }
        if (!containerOk) return;
        kept.Add(key);
        // An added node is copied with its whole current subtree, pruning version keys only.
        foreach (var child in DirectChildren(node))
        {
            if (versionKeys.Contains((string?)child["key"] ?? ""))
            {
                if (versionNodes.TryGetValue((string?)child["key"] ?? "", out var v) && Compatible(KindOf(child), child, v))
                {
                    VisitChildren(child, v, parentAddedKept: true, versionNodes, versionKeys, kept);
                }
                continue;
            }
            MarkAddedSubtree(child, versionNodes, versionKeys, kept);
        }
    }

    private static void VisitChildren(JsonObject current, JsonObject versionNode, bool parentAddedKept,
        Dictionary<string, JsonObject> versionNodes, HashSet<string> versionKeys, HashSet<string> kept)
    {
        var fields = current["fields"] as JsonObject ?? new JsonObject();
        var versionFields = versionNode["fields"] as JsonObject ?? new JsonObject();
        foreach (var (listField, childKind) in ListsOf(KindOf(current)))
        {
            if (listField == "fixed" || fields[listField] is not JsonArray list) continue;
            foreach (var child in list.OfType<JsonObject>())
            {
                var key = (string?)child["key"] ?? "";
                if (versionKeys.Contains(key))
                {
                    if (versionNodes.TryGetValue(key, out var v) && Compatible(KindOf(child), child, v))
                    {
                        VisitChildren(child, v, parentAddedKept: true, versionNodes, versionKeys, kept);
                    }
                }
                else
                {
                    kept.Add(key);
                    MarkAddedSubtree(child, versionNodes, versionKeys, kept);
                }
            }
        }
        foreach (var (singleField, _) in SinglesOf(KindOf(current)))
        {
            if (fields[singleField] is not JsonObject child) continue;
            var key = (string?)child["key"] ?? "";
            if (versionKeys.Contains(key))
            {
                if (versionNodes.TryGetValue(key, out var v) && Compatible(KindOf(child), child, v))
                {
                    VisitChildren(child, v, parentAddedKept: true, versionNodes, versionKeys, kept);
                }
            }
            else if (versionFields[singleField] is null)
            {
                kept.Add(key);
                MarkAddedSubtree(child, versionNodes, versionKeys, kept);
            }
        }
    }

    private static void MarkAddedSubtree(JsonObject node, Dictionary<string, JsonObject> versionNodes, HashSet<string> versionKeys, HashSet<string> kept)
    {
        var key = (string?)node["key"] ?? "";
        if (versionKeys.Contains(key))
        {
            if (versionNodes.TryGetValue(key, out var versionNode) && Compatible(KindOf(node), node, versionNode))
            {
                VisitChildren(node, versionNode, parentAddedKept: true, versionNodes, versionKeys, kept);
            }
            return;
        }
        kept.Add(key);
        foreach (var child in DirectChildren(node))
        {
            MarkAddedSubtree(child, versionNodes, versionKeys, kept);
        }
    }

    private static IEnumerable<(string Field, string ChildKind)> ListsOf(string kind) => kind switch
    {
        "input" => [("options", "option"), ("choices", "choice"), ("fixed", "choice")],
        "option" => [("options", "option")],
        _ => [],
    };

    private static IEnumerable<(string Field, string ChildKind)> SinglesOf(string kind) => kind switch
    {
        "input" => [("extra", "extra"), ("shared", "shared")],
        "option" => [("child", "option")],
        _ => [],
    };

    private static IEnumerable<JsonObject> DirectChildren(JsonObject node)
    {
        if (node["fields"] is not JsonObject fields) yield break;
        foreach (var (field, _) in ListsOf(KindOf(node)))
        {
            if (fields[field] is JsonArray list)
            {
                foreach (var child in list.OfType<JsonObject>()) yield return child;
            }
        }
        foreach (var (field, _) in SinglesOf(KindOf(node)))
        {
            if (fields[field] is JsonObject child) yield return child;
        }
    }

    private static JsonObject DirectPart(string kind, JsonObject node)
    {
        var copy = (JsonObject)node.DeepClone();
        if (copy["fields"] is JsonObject fields)
        {
            foreach (var (field, _) in ListsOf(kind)) fields.Remove(field);
            foreach (var (field, _) in SinglesOf(kind)) fields.Remove(field);
        }
        return copy;
    }

    private static bool ExpectedWriterLoss(JsonArray before, JsonArray after, out HashSet<string> texts) =>
        expectedLoss(before, after, out texts);

    private static bool expectedLoss(JsonArray before, JsonArray after, out HashSet<string> texts)
    {
        var afterNodes = Keyed(after).ToDictionary(p => p.Key, p => p.Node, StringComparer.Ordinal);
        var afterInvariant = InvariantKeys(after);
        var afterTexts = AllTexts(after);
        var lost = new HashSet<string>(StringComparer.Ordinal);
        var any = false;
        WalkBefore(before, ancestorRemoved: false);
        lost.RemoveWhere(afterTexts.Contains);
        texts = lost;
        return any || lost.Count > 0;

        void AddTexts(IEnumerable<string?> values)
        {
            foreach (var value in values)
            {
                if (!string.IsNullOrEmpty(value))
                {
                    any = true;
                    lost.Add(value);
                }
            }
        }

        void WalkBefore(JsonArray list, bool ancestorRemoved)
        {
            foreach (var item in list.OfType<JsonObject>())
            {
                WalkBeforeNode(item, ancestorRemoved);
            }
        }

        void WalkBeforeNode(JsonObject node, bool ancestorRemoved)
        {
            var kind = KindOf(node);
            var key = (string?)node["key"] ?? "";
            var afterNode = afterNodes.GetValueOrDefault(key);
            var paired = afterNode is not null && Compatible(kind, node, afterNode);
            if (kind == "shared")
            {
                if (!ancestorRemoved && (afterNode is null || !paired))
                {
                    any = true;
                }
                return;
            }
            if (paired && afterInvariant.Contains(key))
            {
                var beforeDirect = DirectTextStrings(kind, node).ToList();
                var afterDirect = DirectTextStrings(kind, afterNode!).ToList();
                for (var i = 0; i < beforeDirect.Count; i++)
                {
                    var oldText = beforeDirect[i];
                    if (string.IsNullOrEmpty(oldText)) continue;
                    var newText = i < afterDirect.Count ? afterDirect[i] : null;
                    if (oldText != newText)
                    {
                        any = true;
                        lost.Add(oldText);
                    }
                }
                return;
            }
            if (!paired)
            {
                AddTexts(DirectTextStrings(kind, node));
            }
            else if (kind == "input")
            {
                var beforeDetail = node["fields"]!["detail"] as JsonObject;
                var afterDetail = afterNode!["fields"]!["detail"] as JsonObject;
                if (beforeDetail is not null && afterDetail is null)
                {
                    AddTexts([(string?)beforeDetail["text"]]);
                }
            }
            var childAncestorRemoved = ancestorRemoved || afterNode is null;
            if (node["fields"] is not JsonObject fields) return;
            foreach (var (listField, _) in ListsOf(kind))
            {
                if (listField != "fixed" && fields[listField] is JsonArray list) WalkBefore(list, childAncestorRemoved);
            }
            foreach (var (singleField, _) in SinglesOf(kind))
            {
                if (fields[singleField] is JsonObject child)
                {
                    var childKey = (string?)child["key"] ?? "";
                    var childAfter = afterNodes.GetValueOrDefault(childKey);
                    var childKind = KindOf(child);
                    var childPaired = childAfter is not null && Compatible(childKind, child, childAfter);
                    if (childKind == "shared")
                    {
                        if (!childAncestorRemoved && (childAfter is null || !childPaired)) any = true;
                        continue;
                    }
                    if (!childPaired)
                    {
                        AddTexts(DirectTextStrings(childKind, child));
                    }
                    // Its own children are walked via the lists below only from this node; walk the child separately.
                    WalkBeforeNode(child, childAncestorRemoved);
                }
            }
        }
    }

    private static HashSet<string> InvariantKeys(JsonArray root)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in root.OfType<JsonObject>())
        {
            if (input["fields"] is JsonObject fields && fields["fixed"] is JsonArray fixedList)
            {
                Collect(fixedList);
            }
        }
        return keys;
        void Collect(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    if ((string?)obj["key"] is { } key) keys.Add(key);
                    foreach (var (_, child) in obj) Collect(child);
                    break;
                case JsonArray list:
                    foreach (var child in list) Collect(child);
                    break;
            }
        }
    }

    private static IEnumerable<string?> DirectTextStrings(string kind, JsonObject node)
    {
        if (node["fields"] is not JsonObject fields) return [];
        return kind switch
        {
            "input" => [(string?)fields["label"], (string?)(fields["detail"] as JsonObject)?["text"]],
            "option" => [(string?)fields["text"]],
            "choice" => [(string?)fields["text"]],
            "extra" => [(string?)fields["note"]],
            _ => [],
        };
    }

    private static IEnumerable<(string Field, string? Text)> LanguageTexts(string kind, JsonObject node)
    {
        if (node["fields"] is not JsonObject fields) yield break;
        switch (kind)
        {
            case "input":
                yield return ("label", (string?)fields["label"]);
                break;
            case "option":
                yield return ("text", (string?)fields["text"]);
                break;
            case "choice":
                yield return ("text", (string?)fields["text"]);
                break;
            case "extra":
                yield return ("note", (string?)fields["note"]);
                break;
        }
    }

    private static HashSet<string> AllTexts(JsonNode? node)
    {
        var texts = new HashSet<string>(StringComparer.Ordinal);
        Collect(node);
        return texts;
        void Collect(JsonNode? value)
        {
            switch (value)
            {
                case JsonObject obj:
                    foreach (var (key, child) in obj)
                    {
                        if (key is "label" or "note" or "text" or "headline" && child is JsonValue text &&
                            text.GetValueKind() == JsonValueKind.String && text.GetValue<string>() is { Length: > 0 } s)
                        {
                            texts.Add(s);
                        }
                        else
                        {
                            Collect(child);
                        }
                    }
                    break;
                case JsonArray array:
                    foreach (var child in array) Collect(child);
                    break;
            }
        }
    }

    private static string KindOf(JsonObject node)
    {
        var type = (string?)node["type"];
        if (type == "input" || type == "extra" || type == "hero") return type == "hero" ? "shared" : type;
        if (type == "option") return "option";
        return node.ContainsKey("ref") || node["sys"]?["ref"] is JsonValue ? "shared" : "choice";
    }

    private static bool Compatible(string kind, JsonObject a, JsonObject b)
    {
        if (kind == "shared") return IsShared(a) && IsShared(b) && (string?)a["type"] == (string?)b["type"];
        if (IsShared(a) || IsShared(b)) return false;
        return kind == "choice" ? a["type"] is null && b["type"] is null : (string?)a["type"] == (string?)b["type"];
    }

    private static bool IsShared(JsonObject node) => node.ContainsKey("ref") || node["sys"]?["ref"] is JsonValue;

    private static List<string> Keys(JsonArray array)
    {
        var keys = new List<string>();
        Collect(array);
        return keys;
        void Collect(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (obj["key"] is JsonValue key && key.GetValueKind() == JsonValueKind.String && key.GetValue<string>() is { } text)
                    {
                        keys.Add(text);
                    }
                    foreach (var (_, child) in obj) Collect(child);
                    break;
                case JsonArray items:
                    foreach (var child in items) Collect(child);
                    break;
            }
        }
    }

    private static List<(string Key, JsonObject Node)> Keyed(JsonArray array)
    {
        var result = new List<(string, JsonObject)>();
        Collect(array);
        return result;
        void Collect(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (obj["key"] is JsonValue key && key.GetValueKind() == JsonValueKind.String && key.GetValue<string>() is { } text)
                    {
                        result.Add((text, obj));
                    }
                    foreach (var (_, child) in obj) Collect(child);
                    break;
                case JsonArray items:
                    foreach (var child in items) Collect(child);
                    break;
            }
        }
    }

    private static string StripTexts(JsonArray array)
    {
        var clone = (JsonArray)array.DeepClone();
        Walk(clone);
        return clone.ToJsonString();
        static void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var name in obj.Select(p => p.Key).ToList())
                    {
                        if (name is "label" or "note" or "text" or "headline")
                        {
                            obj[name] = null;
                        }
                        else
                        {
                            Walk(obj[name]);
                        }
                    }
                    break;
                case JsonArray items:
                    foreach (var child in items) Walk(child);
                    break;
            }
        }
    }

    private static JsonObject Input(string key, string? label, string? name, JsonArray? options = null, JsonArray? choices = null,
        JsonObject? detail = null, JsonObject? extra = null, JsonObject? shared = null, JsonArray? @fixed = null) => new()
    {
        ["key"] = key,
        ["type"] = "input",
        ["fields"] = new JsonObject
        {
            ["label"] = label,
            ["name"] = name,
            ["options"] = options ?? new JsonArray(),
            ["choices"] = choices ?? new JsonArray(),
            ["fixed"] = @fixed ?? new JsonArray(),
            ["detail"] = detail,
            ["extra"] = extra,
            ["shared"] = shared,
        },
    };

    private static JsonObject Option(string key, string? value, string? text, JsonObject? child = null, JsonArray? options = null) => new()
    {
        ["key"] = key,
        ["type"] = "option",
        ["fields"] = new JsonObject
        {
            ["value"] = value,
            ["text"] = text,
            ["options"] = options ?? new JsonArray(),
            ["child"] = child,
        },
    };

    private static JsonObject Choice(string key, string? value, string? text) => new()
    {
        ["key"] = key,
        ["fields"] = new JsonObject { ["value"] = value, ["text"] = text },
    };

    private static JsonObject Extra(string key, string? note, string? code) => new()
    {
        ["key"] = key,
        ["type"] = "extra",
        ["fields"] = new JsonObject { ["note"] = note, ["code"] = code },
    };

    private static JsonObject SharedHero(string key) => new()
    {
        ["key"] = key,
        ["type"] = "hero",
        ["ref"] = "ref-" + key,
    };

    private static JsonObject MakeInput(Random rng, ref int keyId, ref int invariantId, int depth)
    {
        var key = "i" + keyId++;
        var options = new List<JsonObject>();
        if (depth > 0)
        {
            for (var i = rng.Next(0, 3); i > 0; i--) options.Add(MakeOption(rng, ref keyId, ref invariantId, depth - 1));
        }
        var choices = new List<JsonObject>();
        for (var i = rng.Next(0, 3); i > 0; i--) choices.Add(MakeChoice(rng, ref keyId, ref invariantId));
        var detail = rng.Next(3) == 0 ? new JsonObject { ["value"] = "v" + invariantId++, ["text"] = null } : null;
        var extra = rng.Next(2) == 0 ? MakeExtra(rng, ref keyId, ref invariantId) : null;
        var shared = rng.Next(3) == 0 ? SharedHero("s" + keyId++) : null;
        return Input(key, null, "n" + invariantId++, new JsonArray([.. options]), new JsonArray([.. choices]), detail, extra, shared);
    }

    private static JsonObject MakeOption(Random rng, ref int keyId, ref int invariantId, int depth)
    {
        var key = "o" + keyId++;
        var options = new List<JsonObject>();
        if (depth > 0)
        {
            for (var i = rng.Next(0, 3); i > 0; i--) options.Add(MakeOption(rng, ref keyId, ref invariantId, depth - 1));
        }
        var child = depth > 0 && rng.Next(4) == 0 ? MakeOption(rng, ref keyId, ref invariantId, depth - 1) : null;
        return Option(key, "v" + invariantId++, null, child, new JsonArray([.. options]));
    }

    private static JsonObject MakeChoice(Random rng, ref int keyId, ref int invariantId) =>
        Choice("c" + keyId++, "v" + invariantId++, null);

    private static JsonObject MakeExtra(Random rng, ref int keyId, ref int invariantId) =>
        Extra("e" + keyId++, null, "n" + invariantId++);

    private static void FillTexts(JsonArray root, Random rng, ref int textId, string locale)
    {
        foreach (var item in root.OfType<JsonObject>()) FillInput(item, rng, ref textId, locale);
    }

    private static void FillInput(JsonObject input, Random rng, ref int textId, string locale)
    {
        var fields = input["fields"]!.AsObject();
        fields["label"] = NewText(rng, ref textId, locale);
        if (fields["detail"] is JsonObject detail) detail["text"] = NewText(rng, ref textId, locale);
        foreach (var option in fields["options"]!.AsArray().OfType<JsonObject>()) FillOption(option, rng, ref textId, locale);
        foreach (var choice in fields["choices"]!.AsArray().OfType<JsonObject>())
        {
            choice["fields"]!["text"] = NewText(rng, ref textId, locale);
        }
        foreach (var choice in fields["fixed"]!.AsArray().OfType<JsonObject>())
        {
            choice["fields"]!["text"] = NewText(rng, ref textId, locale);
        }
        if (fields["extra"] is JsonObject extra) extra["fields"]!["note"] = NewText(rng, ref textId, locale);
    }

    private static void FillOption(JsonObject option, Random rng, ref int textId, string locale)
    {
        var fields = option["fields"]!.AsObject();
        fields["text"] = NewText(rng, ref textId, locale);
        foreach (var child in fields["options"]!.AsArray().OfType<JsonObject>()) FillOption(child, rng, ref textId, locale);
        if (fields["child"] is JsonObject single) FillOption(single, rng, ref textId, locale);
    }

    private static string? NewText(Random rng, ref int textId, string locale)
    {
        var value = textId++;
        return rng.Next(6) == 0 ? null : rng.Next(8) == 0 ? "" : $"{locale}-{value}";
    }

    private sealed record Found(string Kind, JsonObject Node, JsonArray? List, int Index, JsonObject? Owner, string? Field)
    {
        public void Detach()
        {
            if (List is not null) List.RemoveAt(Index);
            else Owner![Field!] = null;
        }
    }

    private static List<Found> FindNodes(JsonArray root)
    {
        var result = new List<Found>();
        for (var i = 0; i < root.Count; i++)
        {
            if (root[i] is JsonObject input) AddInput(input, root, i, null, null);
        }
        return result;
        void AddInput(JsonObject input, JsonArray? list, int index, JsonObject? owner, string? field)
        {
            result.Add(new Found("input", input, list, index, owner, field));
            var fields = input["fields"]!.AsObject();
            AddLists(fields);
            if (fields["extra"] is JsonObject extra) result.Add(new Found("extra", extra, null, 0, fields, "extra"));
            if (fields["shared"] is JsonObject shared) result.Add(new Found("shared", shared, null, 0, fields, "shared"));
        }
        void AddOption(JsonObject option, JsonArray? list, int index, JsonObject? owner, string? field)
        {
            result.Add(new Found("option", option, list, index, owner, field));
            var fields = option["fields"]!.AsObject();
            AddLists(fields);
            if (fields["child"] is JsonObject child) AddOption(child, null, 0, fields, "child");
        }
        void AddLists(JsonObject fields)
        {
            if (fields["options"] is JsonArray options)
            {
                for (var i = 0; i < options.Count; i++)
                {
                    if (options[i] is JsonObject option) AddOption(option, options, i, null, null);
                }
            }
            if (fields["choices"] is JsonArray choices)
            {
                for (var i = 0; i < choices.Count; i++)
                {
                    if (choices[i] is JsonObject choice) result.Add(new Found("choice", choice, choices, i, null, null));
                }
            }
            if (fields["fixed"] is JsonArray fixedChoices)
            {
                for (var i = 0; i < fixedChoices.Count; i++)
                {
                    if (fixedChoices[i] is JsonObject choice) result.Add(new Found("choice", choice, fixedChoices, i, null, null));
                }
            }
        }
    }

    private static List<(JsonArray List, string Kind)> AllLists(JsonArray root)
    {
        var lists = new List<(JsonArray, string)> { (root, "input") };
        foreach (var node in FindNodes(root))
        {
            if (node.Kind == "input")
            {
                lists.Add((node.Node["fields"]!["options"]!.AsArray(), "option"));
                lists.Add((node.Node["fields"]!["choices"]!.AsArray(), "choice"));
                lists.Add((node.Node["fields"]!["fixed"]!.AsArray(), "choice"));
            }
            else if (node.Kind == "option")
            {
                lists.Add((node.Node["fields"]!["options"]!.AsArray(), "option"));
            }
        }
        return lists;
    }

    private static List<(JsonObject Owner, string Field, string Kind)> AllSingles(JsonArray root)
    {
        var singles = new List<(JsonObject, string, string)>();
        foreach (var node in FindNodes(root))
        {
            if (node.Kind == "input")
            {
                singles.Add((node.Node["fields"]!.AsObject(), "extra", "extra"));
                singles.Add((node.Node["fields"]!.AsObject(), "shared", "shared"));
            }
            else if (node.Kind == "option")
            {
                singles.Add((node.Node["fields"]!.AsObject(), "child", "option"));
            }
        }
        return singles;
    }

    private static void ApplyEdit(JsonArray root, Random rng, ref int keyId, ref int textId, ref int invariantId, string locale)
    {
        var choice = rng.Next(11);
        var nodes = FindNodes(root);
        switch (choice)
        {
            case 0:
            case 1:
                EditText(root, rng, ref textId, locale);
                break;
            case 2:
                EditInvariant(root, rng, ref invariantId);
                break;
            case 3:
                AddNode(root, rng, ref keyId, ref invariantId, locale, ref textId);
                break;
            case 4:
                if (nodes.Count > 0) nodes[rng.Next(nodes.Count)].Detach();
                break;
            case 5:
                MoveOption(root, rng, ref keyId, ref invariantId, locale, ref textId);
                break;
            case 6:
                MoveSingle(root, rng, ref keyId, ref invariantId, locale, ref textId, "extra");
                break;
            case 7:
                MoveSingle(root, rng, ref keyId, ref invariantId, locale, ref textId, "shared");
                break;
            case 8:
                MoveChoice(root, rng);
                break;
            case 9:
                ReplaceKey(nodes, rng, ref keyId);
                break;
            default:
                ReorderOrSet(root, rng, ref keyId, ref invariantId, locale, ref textId);
                break;
        }
    }

    private static void EditText(JsonArray root, Random rng, ref int textId, string locale)
    {
        var slots = new List<(JsonObject Owner, string Field)>();
        foreach (var item in FindNodes(root))
        {
            if (item.Kind == "input")
            {
                var fields = item.Node["fields"]!.AsObject();
                slots.Add((fields, "label"));
                if (fields["detail"] is JsonObject detail) slots.Add((detail, "text"));
            }
            else if (item.Kind == "option" || item.Kind == "choice")
            {
                slots.Add((item.Node["fields"]!.AsObject(), "text"));
            }
            else if (item.Kind == "extra")
            {
                slots.Add((item.Node["fields"]!.AsObject(), "note"));
            }
        }
        if (slots.Count == 0) return;
        var slot = slots[rng.Next(slots.Count)];
        slot.Owner[slot.Field] = NewText(rng, ref textId, locale);
    }

    private static void EditInvariant(JsonArray root, Random rng, ref int invariantId)
    {
        var slots = new List<(JsonObject Owner, string Field)>();
        foreach (var item in FindNodes(root))
        {
            if (item.Kind == "input") slots.Add((item.Node["fields"]!.AsObject(), "name"));
            else if (item.Kind == "option" || item.Kind == "choice") slots.Add((item.Node["fields"]!.AsObject(), "value"));
            else if (item.Kind == "extra") slots.Add((item.Node["fields"]!.AsObject(), "code"));
        }
        if (slots.Count == 0) return;
        var slot = slots[rng.Next(slots.Count)];
        slot.Owner[slot.Field] = "inv" + invariantId++;
    }

    private static void AddNode(JsonArray root, Random rng, ref int keyId, ref int invariantId, string locale, ref int textId)
    {
        var lists = AllLists(root);
        var singles = AllSingles(root);
        var pick = rng.Next(6);
        if (pick == 0)
        {
            var input = MakeInput(rng, ref keyId, ref invariantId, 0);
            FillInput(input, rng, ref textId, locale);
            root.Insert(rng.Next(root.Count + 1), input);
        }
        else if (pick == 1)
        {
            var list = lists.Where(l => l.Kind == "option").ToList();
            if (list.Count == 0) return;
            var target = list[rng.Next(list.Count)].List;
            var option = MakeOption(rng, ref keyId, ref invariantId, 0);
            FillOption(option, rng, ref textId, locale);
            target.Insert(rng.Next(target.Count + 1), option);
        }
        else if (pick == 2)
        {
            var list = lists.Where(l => l.Kind == "choice").ToList();
            if (list.Count == 0) return;
            var target = list[rng.Next(list.Count)].List;
            var choice = MakeChoice(rng, ref keyId, ref invariantId);
            choice["fields"]!["text"] = NewText(rng, ref textId, locale);
            target.Insert(rng.Next(target.Count + 1), choice);
        }
        else
        {
            var empty = singles.Where(s => s.Owner[s.Field] is null && s.Kind == (pick == 3 ? "extra" : pick == 4 ? "shared" : "option")).ToList();
            if (empty.Count == 0) return;
            var slot = empty[rng.Next(empty.Count)];
            JsonObject node = slot.Kind switch
            {
                "extra" => MakeExtra(rng, ref keyId, ref invariantId),
                "shared" => SharedHero("s" + keyId++),
                _ => MakeOption(rng, ref keyId, ref invariantId, 0),
            };
            if (slot.Kind == "extra") node["fields"]!["note"] = NewText(rng, ref textId, locale);
            else if (slot.Kind == "option") node["fields"]!["text"] = NewText(rng, ref textId, locale);
            slot.Owner[slot.Field] = node;
        }
    }

    private static void MoveOption(JsonArray root, Random rng, ref int keyId, ref int invariantId, string locale, ref int textId)
    {
        var options = FindNodes(root).Where(n => n.Kind == "option").ToList();
        if (options.Count == 0) return;
        var source = options[rng.Next(options.Count)];
        var moved = (JsonObject)source.Node.DeepClone();
        source.Detach();
        var lists = AllLists(root).Where(l => l.Kind == "option").ToList();
        var singles = AllSingles(root).Where(s => s.Kind == "option").ToList();
        var how = rng.Next(3);
        if (how == 0 && lists.Count > 0)
        {
            var target = lists[rng.Next(lists.Count)].List;
            target.Insert(rng.Next(target.Count + 1), moved);
        }
        else if (how == 1 && singles.Count > 0)
        {
            var slot = singles[rng.Next(singles.Count)];
            slot.Owner[slot.Field] = moved;
        }
        else if (lists.Count > 0)
        {
            var target = lists[rng.Next(lists.Count)].List;
            var parent = MakeOption(rng, ref keyId, ref invariantId, 0);
            parent["fields"]!["text"] = NewText(rng, ref textId, locale);
            parent["fields"]!["child"] = moved;
            target.Insert(rng.Next(target.Count + 1), parent);
        }
        else
        {
            var input = MakeInput(rng, ref keyId, ref invariantId, 0);
            input["fields"]!["options"] = new JsonArray(moved);
            root.Insert(rng.Next(root.Count + 1), input);
        }
        if (rng.Next(2) == 0 && moved["fields"]!["child"] is null)
        {
            var child = MakeOption(rng, ref keyId, ref invariantId, 0);
            child["fields"]!["text"] = NewText(rng, ref textId, locale);
            moved["fields"]!["child"] = child;
        }
    }

    private static void MoveSingle(JsonArray root, Random rng, ref int keyId, ref int invariantId, string locale, ref int textId, string kind)
    {
        var singles = FindNodes(root).Where(n => n.Kind == kind).ToList();
        if (singles.Count == 0) return;
        var source = singles[rng.Next(singles.Count)];
        var moved = (JsonObject)source.Node.DeepClone();
        source.Detach();
        var slots = AllSingles(root).Where(s => s.Kind == kind).ToList();
        if (rng.Next(2) == 0 && slots.Count > 0)
        {
            var slot = slots[rng.Next(slots.Count)];
            slot.Owner[slot.Field] = moved;
        }
        else
        {
            var input = MakeInput(rng, ref keyId, ref invariantId, 0);
            input["fields"]![kind == "extra" ? "extra" : "shared"] = moved;
            input["fields"]!["label"] = NewText(rng, ref textId, locale);
            root.Insert(rng.Next(root.Count + 1), input);
        }
    }

    private static void MoveChoice(JsonArray root, Random rng)
    {
        var choices = FindNodes(root).Where(n => n.Kind == "choice").ToList();
        if (choices.Count == 0) return;
        var source = choices[rng.Next(choices.Count)];
        var moved = (JsonObject)source.Node.DeepClone();
        source.Detach();
        var lists = AllLists(root).Where(l => l.Kind == "choice").ToList();
        if (lists.Count == 0) return;
        var target = lists[rng.Next(lists.Count)].List;
        target.Insert(rng.Next(target.Count + 1), moved);
    }

    private static void ReplaceKey(List<Found> nodes, Random rng, ref int keyId)
    {
        var leaves = nodes.Where(n => !DirectChildren(n.Node).Any()).ToList();
        if (leaves.Count == 0) return;
        var node = leaves[rng.Next(leaves.Count)].Node;
        node["key"] = (KindOf(node) == "input" ? "i" : KindOf(node) == "option" ? "o" : KindOf(node) == "choice" ? "c" : KindOf(node) == "extra" ? "e" : "s") + keyId++;
    }

    private static void ReorderOrSet(JsonArray root, Random rng, ref int keyId, ref int invariantId, string locale, ref int textId)
    {
        if (rng.Next(2) == 0)
        {
            var lists = AllLists(root).Where(l => l.List.Count > 1).ToList();
            if (lists.Count > 0)
            {
                var list = lists[rng.Next(lists.Count)].List;
                var from = rng.Next(list.Count);
                var item = list[from]!;
                list.RemoveAt(from);
                list.Insert(rng.Next(list.Count + 1), item);
                return;
            }
        }
        var inputs = FindNodes(root).Where(n => n.Kind == "input").ToList();
        if (inputs.Count == 0) return;
        var fields = inputs[rng.Next(inputs.Count)].Node["fields"]!.AsObject();
        var which = rng.Next(4);
        if (which == 0)
        {
            fields["detail"] = fields["detail"] is null
                ? new JsonObject { ["value"] = "v" + invariantId++, ["text"] = NewText(rng, ref textId, locale) }
                : null;
        }
        else if (which == 1)
        {
            fields["extra"] = fields["extra"] is null ? MakeExtra(rng, ref keyId, ref invariantId) : null;
            if (fields["extra"] is JsonObject extra) extra["fields"]!["note"] = NewText(rng, ref textId, locale);
        }
        else if (which == 2)
        {
            fields["shared"] = fields["shared"] is null ? SharedHero("s" + keyId++) : null;
        }
        else
        {
            var options = FindNodes(root).Where(n => n.Kind == "option").ToList();
            if (options.Count > 0)
            {
                var optionFields = options[rng.Next(options.Count)].Node["fields"]!.AsObject();
                optionFields["child"] = optionFields["child"] is null ? MakeOption(rng, ref keyId, ref invariantId, 0) : null;
                if (optionFields["child"] is JsonObject child) child["fields"]!["text"] = NewText(rng, ref textId, locale);
            }
        }
    }
}
