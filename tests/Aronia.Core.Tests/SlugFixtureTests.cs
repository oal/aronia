using System.Text.Json.Nodes;
using Aronia.Content;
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

    public static TheoryData<string, bool> ValidCases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var item in Load("valid.json")["cases"]!.AsArray())
        {
            data.Add((string)item!["slug"]!, (bool)item["valid"]!);
        }
        return data;
    }

    /// <summary>The shared valid fixtures: the public Slug type, publishing's check, and the admin's isValidSlug agree.</summary>
    [Theory]
    [MemberData(nameof(ValidCases))]
    public void Accepts_valid_slugs_and_refuses_the_rest(string slug, bool valid)
    {
        Assert.Equal(valid, new Slug(slug).IsValid);
        var fields = TestSchemas.Article.CreateDefaults();
        fields["slug"] = slug;
        fields["heading"] = "Hi";
        fields["publishedOn"] = "2027-03-01";
        var issues = FieldValues.Check(TestSchemas.Article, fields);
        Assert.Equal(!valid, issues.Any(i => i.Path == "/fields/slug"));
        if (!valid && slug.Length > 0)
        {
            var issue = issues.Single(i => i.Path == "/fields/slug");
            Assert.Contains("'-' and '_' inside", issue.Message, StringComparison.Ordinal);
        }
    }

    private static JsonNode Load(string name = "cases.json")
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "tests", "fixtures", "slugs", name)))!;
            }
        }
        throw new InvalidOperationException("The repository root (Aronia.slnx) wasn't found.");
    }
}
