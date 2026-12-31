using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>Random lists in two or three languages, aligned: a few keys at any depth, with types and shapes that clash.</summary>
public sealed partial class MatchedListsTests
{
    [Fact]
    public void Align_brings_a_nested_item_in_line_when_its_outer_item_is_replaced_and_a_third_language_has_it_elsewhere()
    {
        var en = List(new JsonObject
        {
            ["key"] = "outer", ["type"] = "option",
            ["fields"] = new JsonObject { ["options"] = List(new JsonObject
            {
                ["key"] = "moved", ["type"] = "option",
                ["fields"] = new JsonObject { ["text"] = "Moved en", ["options"] = List(Option("leaf", "v", "Leaf en")) },
            }) },
        });
        var nb = List(FieldSet("outer", "input", "Outer nb", "inv"));
        var de = List(Option("moved", null, "Moved de"));

        var result = MatchedLists.Align(Schema, Inputs, MatchedContext.Entry, "nb", [("en", en), ("nb", nb), ("de", de)]);

        Assert.All(result, a => Assert.True(MatchedLists.Aligned(Schema, Inputs, MatchedContext.Entry, result[0].List, a.List), a.List.ToJsonString()));
        Assert.Contains("Leaf en", result[0].List.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Align_pairs_items_stored_without_keys_by_place_and_gives_them_the_same_key()
    {
        static JsonArray Stored(string locale) => List(FieldSet("a", "input", "Label " + locale, "inv",
            choices: new JsonArray(new JsonObject { ["fields"] = new JsonObject { ["value"] = "v", ["text"] = "Choice " + locale } })));

        var result = MatchedLists.Align(Schema, Inputs, MatchedContext.Entry, "en", [("en", Stored("en")), ("nb", Stored("nb"))]);

        var choices = result.Select(a => (JsonObject)Assert.Single(Nested(Item(a.List, "a")!, "choices")!.AsArray())!).ToList();
        Assert.Equal(["Choice en", "Choice nb"], choices.Select(c => (string?)c["fields"]!["text"]));
        Assert.NotNull((string?)choices[0]["key"]);
        Assert.Equal((string?)choices[0]["key"], (string?)choices[1]["key"]);
        Assert.All(result, a => Assert.False(a.LostTexts || a.LostInvariantValues));
    }

    [Theory]
    [InlineData("inputs", false)]
    [InlineData("ordinary", false)]
    [InlineData("ordinary", true)]
    public void Align_of_random_languages_is_aligned_settled_and_says_what_it_lost(string fieldKey, bool someWithoutKeys)
    {
        var field = Schema.FindType("form")!.FindField(fieldKey)!;
        for (var seed = 0; seed < 4000; seed++)
        {
            var random = new Random(seed);
            var languages = new[] { "en", "nb", "de" }.Take(2 + random.Next(2))
                .Select(l => (Locale: l, List: (JsonArray?)new RandomList(random, l, someWithoutKeys).Items(["input", "input", "option", "hero"], 0))).ToList();
            var from = languages[random.Next(languages.Count)];

            var aligned = MatchedLists.Align(Schema, field, MatchedContext.Entry, from.Locale, languages);

            var told = $"seed {seed} from {from.Locale}: " + string.Join("\n", languages.Select(l => $"{l.Locale} {l.List!.ToJsonString()}"));
            Assert.All(aligned, a => Assert.True(MatchedLists.Aligned(Schema, field, MatchedContext.Entry, aligned[0].List, a.List), told));
            var again = MatchedLists.Align(Schema, field, MatchedContext.Entry, from.Locale, [.. aligned.Select(a => (a.Locale, (JsonArray?)a.List))]);
            Assert.False(again.Any(a => a.Changed), told);
            Assert.True(someWithoutKeys || from.List!.Select(i => (string?)i!["key"]).SequenceEqual(
                aligned.Single(a => a.Locale == from.Locale).List.Take(from.List!.Count).Select(i => (string?)i!["key"])), told);
            foreach (var (alignment, before) in aligned.Zip(languages))
            {
                var keys = Strings(alignment.List, keys: true).ToList();
                Assert.True(keys.Count == keys.Distinct(StringComparer.Ordinal).Count(), told);
                var kept = Strings(alignment.List, keys: false).ToHashSet(StringComparer.Ordinal);
                var lost = Strings(before.List, keys: false).Any(text => !kept.Contains(text));
                Assert.True(!lost || alignment.Changed && (alignment.LostTexts || alignment.LostInvariantValues), told);
                Assert.True(!lost || alignment.Locale != from.Locale, told);
            }
        }
    }

    /// <summary>The keys of a tree's items, or the values this generator wrote.</summary>
    private static IEnumerable<string> Strings(JsonNode? node, bool keys) => node switch
    {
        JsonObject item => item.SelectMany(p => p.Key == "key" ? keys && p.Value is not null ? [(string)p.Value!] : [] : Strings(p.Value, keys)),
        JsonArray list => list.SelectMany(n => Strings(n, keys)),
        JsonValue value when !keys && value.TryGetValue<string>(out var text) && text.Contains('#', StringComparison.Ordinal) => [text],
        _ => [],
    };

    private sealed class RandomList(Random random, string locale, bool someWithoutKeys)
    {
        private readonly HashSet<string> _used = new(StringComparer.Ordinal);
        private int _texts;

        public JsonArray Items(IReadOnlyList<string> types, int depth) =>
            new([.. Enumerable.Range(0, depth > 4 ? 0 : random.Next(depth > 2 ? 2 : 4)).Select(_ => Component(types[random.Next(types.Count)], depth)).OfType<JsonObject>()]);

        private string? Key() =>
            Enumerable.Range(0, 6).Select(_ => "k" + random.Next(9)).FirstOrDefault(_used.Add);

        private string? Stored(string key) => someWithoutKeys && random.Next(4) == 0 ? null : key;

        private string Text() => $"{locale}#{_texts++}";

        private JsonObject? Component(string type, int depth)
        {
            if (Key() is not { } key)
            {
                return null;
            }
            if (type == "hero")
            {
                return new JsonObject { ["key"] = key, ["type"] = type, ["ref"] = $"0195f3a2-5b1c-7d2e-8f3a-00000000000{random.Next(3)}" };
            }
            var fields = Fields(Schema.FindType(type)!, depth + 1);
            if (random.Next(12) == 0)
            {
                fields["unknown"] = Text();
            }
            return new JsonObject { ["key"] = Stored(key), ["type"] = type, ["fields"] = fields };
        }

        private JsonObject Fields(IFieldSet set, int depth)
        {
            var fields = new JsonObject();
            foreach (var field in set.Fields.Where(_ => random.Next(12) != 0))
            {
                fields[field.Key] = field.Kind switch
                {
                    FieldKind.Components => Items(field.Components, depth),
                    FieldKind.Objects => new JsonArray([.. Enumerable.Range(0, depth > 4 ? 0 : random.Next(3)).Select(_ => Key()).OfType<string>()
                        .Select(key => new JsonObject { ["key"] = Stored(key), ["fields"] = Fields(field.Object!, depth + 1) })]),
                    FieldKind.Object => depth > 4 || random.Next(2) == 0 ? null : Fields(field.Object!, depth + 1),
                    FieldKind.Component => depth > 4 || random.Next(2) == 0 ? null : Component(field.Components[0], depth),
                    _ => random.Next(3) == 0 ? null : Text(),
                };
            }
            return fields;
        }
    }
}
