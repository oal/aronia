using System.Text.Json.Nodes;
using Aronia.Content;

namespace Aronia.Core.Tests;

/// <summary>
/// The shared link addresses in tests/fixtures/links, also run by <c>@aronia-cms/richtext</c>'s tests
/// (<c>richtext.test.ts</c>): <see cref="Markdown.IsSafeHref"/> keeps the same ones as <c>isSafeHref</c>.
/// </summary>
public sealed class LinkFixtureTests
{
    [Fact]
    public void Keeps_the_addresses_the_front_end_does()
    {
        var cases = Load()["cases"]!.AsArray();
        Assert.NotEmpty(cases);
        Assert.All(cases, c => Assert.True((bool)c!["safe"]! == Markdown.IsSafeHref((string)c["href"]!), c.ToJsonString()));
    }

    private static JsonNode Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "tests", "fixtures", "links", "cases.json")))!;
            }
        }
        throw new InvalidOperationException("The repository root (Aronia.slnx) wasn't found.");
    }
}
