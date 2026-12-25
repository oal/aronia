using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>
/// The shared address fixtures in tests/fixtures/addresses, also run by <c>@aronia-cms/preview</c>'s tests
/// (<c>addresses.test.ts</c>) and <c>Aronia.Razor</c>'s (<c>FixtureTests</c>): the engine marks a component's fields with the
/// addresses the front ends give them (docs/spec/07-frontend.md#visual-editing).
/// </summary>
public sealed class AddressFixtureTests
{
    /// <summary>An entry and a component with the same fields, so the fixtures' components nest in any order.</summary>
    private const string Fields = """
        [
          { "key": "text", "kind": "text", "nullable": true, "placeholder": "Hint" },
          { "key": "source", "kind": "object", "nullable": true, "object": "Source" },
          { "key": "list", "kind": "components", "default": [], "components": ["part"] },
          { "key": "one", "kind": "component", "nullable": true, "components": ["part"] },
          { "key": "body", "kind": "richText", "nullable": true, "components": ["part"] }
        ]
        """;

    private static readonly ContentSchema Schema = ContentSchema.Parse($$"""
        {
          "formatVersion": 1, "hash": "sha256:addresses",
          "sites": [ { "id": "main", "locales": ["en", "nb"], "defaultLocale": "en", "urlStrategy": "localePrefix" } ],
          "types": [
            { "key": "page", "name": "Page", "kind": "entry", "fields": {{Fields}} },
            { "key": "part", "name": "Part", "kind": "component", "standalone": true, "fields": {{Fields}} }
          ],
          "objects": [ { "name": "Source", "fields": [ { "key": "name", "kind": "text", "nullable": true, "placeholder": "Hint" } ] } ]
        }
        """);

    public static TheoryData<string> Cases() => [.. Fixture()["cases"]!.AsArray().Select(c => (string)c!["name"]!)];

    [Theory]
    [MemberData(nameof(Cases))]
    public void Marks_a_field_with_the_address_the_front_ends_give_it(string name)
    {
        var fixture = Fixture();
        var c = fixture["cases"]!.AsArray().Single(c => (string?)c!["name"] == name)!;

        // The innermost fields first, then each component around them.
        var value = new JsonObject { ["name"] = "x" };
        var fields = (string)c["field"]! == "source.name" ? new JsonObject { ["source"] = value } : new JsonObject { [(string)c["field"]!] = "x" };
        var leaf = fields;
        foreach (var place in c["in"]!.AsArray().Reverse())
        {
            var sys = place!["sys"]?.DeepClone() ?? new JsonObject { ["ref"] = null };
            var key = (string)place["key"]!;
            JsonNode held = (string)place["holds"]! switch
            {
                "list" => new JsonArray(new JsonObject { ["key"] = key, ["type"] = "part", ["sys"] = sys, ["fields"] = fields }),
                "one" => new JsonObject { ["key"] = key, ["type"] = "part", ["sys"] = sys, ["fields"] = fields },
                "richText" => new JsonObject
                {
                    ["type"] = "doc",
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "component",
                        ["attrs"] = new JsonObject { ["key"] = key, ["componentType"] = "part", ["sys"] = sys, ["fields"] = fields },
                    }),
                },
                var other => throw new InvalidOperationException($"The fixture '{name}' has an unknown place '{other}'."),
            };
            fields = new JsonObject { [(string)place["field"]!] = held };
        }

        StegaMarker.Mark(Schema, Schema.FindType("page")!, fields, Guid.Parse((string)fixture["entry"]!["id"]!), (string)fixture["entry"]!["locale"]!);

        var marked = (string)(leaf["source"] is { } source ? source["name"] : leaf[(string)c["field"]!])!;
        Assert.Equal((bool?)c["unmarked"] == true ? null : (string?)c["address"], Stega.Decode(marked));
    }


    [Theory]
    [MemberData(nameof(Cases))]
    public void Hint_key_is_the_entry_and_path_of_the_address_without_its_locale(string name)
    {
        var fixture = Fixture();
        var c = fixture["cases"]!.AsArray().Single(c => (string?)c!["name"] == name)!;
        var fields = new JsonObject
        {
            [(string)c["field"]! == "source.name" ? "source" : (string)c["field"]!] =
                (string)c["field"]! == "source.name" ? new JsonObject { ["name"] = null } : null,
        };
        foreach (var place in c["in"]!.AsArray().Reverse())
        {
            var sys = place!["sys"]?.DeepClone() ?? new JsonObject { ["ref"] = null };
            var key = (string)place["key"]!;
            JsonNode held = (string)place["holds"]! switch
            {
                "list" => new JsonArray(new JsonObject { ["key"] = key, ["type"] = "part", ["sys"] = sys, ["fields"] = fields }),
                "one" => new JsonObject { ["key"] = key, ["type"] = "part", ["sys"] = sys, ["fields"] = fields },
                "richText" => new JsonObject
                {
                    ["type"] = "doc",
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "component",
                        ["attrs"] = new JsonObject { ["key"] = key, ["componentType"] = "part", ["sys"] = sys, ["fields"] = fields },
                    }),
                },
                var other => throw new InvalidOperationException($"The fixture '{name}' has an unknown place '{other}'."),
            };
            fields = new JsonObject { [(string)place["field"]!] = held };
        }
        var entry = Guid.Parse((string)fixture["entry"]!["id"]!);
        var hints = HintMarker.Hints(Schema, Schema.FindType("page")!, fields, entry, Reader.Preview, null);
        var address = (string)c["address"]!;
        var first = address.IndexOf(':');
        var second = address.IndexOf(':', first + 1);
        var expected = address[..first] + ":" + address[(second + 1)..];
        Assert.True(hints.ContainsKey(expected), $"{name}: expected {expected} in {hints.ToJsonString()}");
    }

    private static JsonNode Fixture()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "tests", "fixtures", "addresses", "cases.json")))!;
            }
        }
        throw new InvalidOperationException("Can't find the repository root (Aronia.slnx).");
    }
}
