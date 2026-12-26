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
        // The manifest lists computed values apart from fields.
        var computed = new JsonArray();
        var fields = type["fields"]!.AsArray();
        foreach (var field in fields.Where(f => (bool?)f!["computed"] == true).ToList())
        {
            fields.Remove(field);
            field!.AsObject().Remove("computed");
            computed.Add((JsonNode)field);
        }
        type["computed"] = computed;
        var manifest = new JsonObject
        {
            ["formatVersion"] = 1, ["hash"] = "sha256:titles",
            ["sites"] = JsonNode.Parse("""[ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "localePrefix" } ]"""),
            ["types"] = new JsonArray(type),
        };
        var schema = ContentSchema.Parse(manifest.ToJsonString()).FindType("thing")!;

        Assert.Equal((string?)item["title"], EntryLoader.Title(schema, item["fields"]!.AsObject()));
    }

    [Fact]
    public void An_asset_with_a_blank_title_goes_by_its_file_name()
    {
        var manifest = new JsonObject
        {
            ["formatVersion"] = 1, ["hash"] = "sha256:asset-title",
            ["sites"] = JsonNode.Parse("""[ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "localePrefix" } ]"""),
            ["types"] = new JsonArray(new JsonObject
            {
                ["key"] = "image", ["name"] = "Image", ["kind"] = "asset", ["assetKind"] = "image", ["titleField"] = "title",
                ["fields"] = new JsonArray(JsonNode.Parse("""{ "key": "title", "kind": "text" }"""), JsonNode.Parse("""{ "key": "blob", "kind": "blob" }""")),
            }),
        };
        var type = ContentSchema.Parse(manifest.ToJsonString()).FindType("image")!;

        Assert.Equal("photo.jpg", EntryLoader.Title(type, new JsonObject { ["title"] = " \t\n", ["blob"] = new JsonObject { ["name"] = "photo.jpg" } }));
        Assert.Null(EntryLoader.Title(type, new JsonObject { ["title"] = "  ", ["blob"] = new JsonObject() }));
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
