using System.Text.Json.Nodes;
using Aronia.Operations.Entries;

namespace Aronia.Core.Tests;

/// <summary>
/// The shared slug fixtures in tests/fixtures/slugs, also run by the admin's tests (<c>packages/admin/test/slug.test.ts</c>):
/// the admin's copy of the slug rule, which follows the title while typing, gives what the core's
/// <see cref="Routing.Slugify"/> gives (<c>""</c> where the core gives none).
/// </summary>
public sealed class SlugFixtureTests
{
    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var item in Load()["cases"]!.AsArray())
        {
            data.Add((string)item!["text"]!, (string)item["slug"]!);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Slugifies_the_fixture_like_the_admin(string text, string slug) => Assert.Equal(slug, Routing.Slugify(text) ?? "");

    private static JsonNode Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "tests", "fixtures", "slugs", "cases.json")))!;
            }
        }
        throw new InvalidOperationException("The repository root (Aronia.slnx) wasn't found.");
    }
}
