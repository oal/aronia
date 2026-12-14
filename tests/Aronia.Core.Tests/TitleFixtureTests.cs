using System.Text.Json.Nodes;
using Aronia.Operations.Entries;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>
/// The shared title fixtures in tests/fixtures/titles, also run by the admin's tests (<c>packages/admin/test/title.test.ts</c>):
/// the admin's copy of the title rule, which names an entry while it is being typed, gives what the core's
/// <see cref="EntryLoader.Title"/> stores as <c>sys.title</c>.
/// </summary>
public sealed class TitleFixtureTests
{
    public static TheoryData<string> Cases()
    {
        var data = new TheoryData<string>();
        foreach (var item in Load()["cases"]!.AsArray())
        {
            data.Add((string)item!["name"]!);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Titles_the_fixture_like_the_admin(string name)
    {
        var item = Load()["cases"]!.AsArray().Single(c => (string)c!["name"]! == name)!;
        var type = new JsonObject
        {
            ["key"] = "thing", ["name"] = "Thing", ["kind"] = "entry",
            ["titleField"] = item["type"]!["titleField"]?.DeepClone(),
            ["fields"] = item["type"]!["fields"]!.DeepClone(),
        };
        if (item["type"]!["assetKind"] is { } assetKind)
        {
            type["kind"] = "asset";
            type["assetKind"] = assetKind.DeepClone();
            type["fields"]!.AsArray().Insert(0, JsonNode.Parse("""{ "key": "blob", "kind": "blob" }"""));
        }
        var manifest = new JsonObject
        {
            ["formatVersion"] = 1, ["hash"] = "sha256:titles",
            ["sites"] = JsonNode.Parse("""[ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "localePrefix" } ]"""),
            ["types"] = new JsonArray(type),
        };
        var schema = ContentSchema.Parse(manifest.ToJsonString()).FindType("thing")!;

        Assert.Equal((string?)item["title"], EntryLoader.Title(schema, item["fields"]!.AsObject()));
    }

    private static JsonNode Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "tests", "fixtures", "titles", "cases.json")))!;
            }
        }
        throw new InvalidOperationException("The repository root (Aronia.slnx) wasn't found.");
    }
}
