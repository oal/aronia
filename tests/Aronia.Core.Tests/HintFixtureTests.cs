using System.Text.Json.Nodes;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>
/// The shared hint fixtures in tests/fixtures/hints, also run by the admin's tests (<c>packages/admin/test/hints.test.ts</c>):
/// a field's name and placeholder in the language of the admin.
/// </summary>
public sealed class HintFixtureTests
{
    public static TheoryData<string, string, string?> Cases()
    {
        var data = new TheoryData<string, string, string?>();
        foreach (var c in Load()["cases"]!.AsArray())
        {
            data.Add((string)c!["name"]!, (string)c["label"]!, (string?)c["placeholder"]);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Resolves_a_fields_name_and_placeholder_like_the_admin(string name, string label, string? placeholder)
    {
        var fixture = Load();
        var schema = ContentSchema.Parse(fixture["manifest"]!.ToJsonString());
        var c = fixture["cases"]!.AsArray().Single(c => (string?)c!["name"] == name)!;
        var owner = c["owner"]!.AsObject();
        IFieldSet set = owner.ContainsKey("type")
            ? schema.FindType((string)owner["type"]!)!
            : schema.Objects.Single(o => o.Name == (string)owner["object"]!);
        var field = set.FindField((string)c["field"]!)!;
        var actual = FieldHints.Resolve(schema, set, field, (string?)c["language"], (string?)owner["usedIn"]);
        Assert.Equal(label, actual.Label);
        Assert.Equal(placeholder, actual.Placeholder);
    }

    private static JsonNode Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "tests", "fixtures", "hints", "cases.json")))!;
            }
        }
        throw new InvalidOperationException("Can't find the repository root (Aronia.slnx).");
    }
}
