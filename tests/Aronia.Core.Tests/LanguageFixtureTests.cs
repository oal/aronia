using System.Text.Json.Nodes;
using Aronia.Operations.Users;

namespace Aronia.Core.Tests;

/// <summary>
/// The shared UI-language cases in tests/fixtures/languages, also run by the admin's tests
/// (<c>packages/admin/test/language.test.ts</c>): <see cref="UiLanguages.Negotiate"/> gives what <c>pickLanguage</c>
/// gives, with the browser's order deciding and <c>no</c> and <c>nn</c> counted as <c>nb</c>.
/// </summary>
public sealed class LanguageFixtureTests
{
    public static TheoryData<string?, string, string> Cases()
    {
        var data = new TheoryData<string?, string, string>();
        foreach (var item in Load()["cases"]!.AsArray())
        {
            data.Add((string?)item!["preference"], (string)item["acceptLanguage"]!, (string)item["language"]!);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Chooses_the_language_the_fixture_expects(string? preference, string acceptLanguage, string language) =>
        Assert.Equal(language, UiLanguages.Negotiate(preference, acceptLanguage));

    private static JsonNode Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "tests", "fixtures", "languages", "cases.json")))!;
            }
        }
        throw new InvalidOperationException("The repository root (Aronia.slnx) wasn't found.");
    }
}
