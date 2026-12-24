using System.Diagnostics;
using System.Text.Json.Nodes;
using Aronia.Content;

namespace Aronia.Core.Tests;

/// <summary>
/// The shared sorting fixtures in tests/fixtures/sorting/words.json: word lists in each supported language's
/// order and the general order, readable down the page. The integration suite inserts their keys into both
/// databases. The second test runs the fixtures once in a child process with invariant globalization.
/// </summary>
public sealed class SortingFixtureTests
{
    [Fact]
    public void Word_lists_are_strictly_ordered_by_their_language()
    {
        CheckFixture();
    }

    /// <summary>The whole fixture file.</summary>
    public static JsonNode Fixture() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Program.Root(), "tests", "fixtures", "sorting", "words.json")))!;

    /// <summary>The fixture lists, in file order.</summary>
    public static IReadOnlyList<(string Name, string Locale, string[] Words)> Lists()
    {
        var lists = new List<(string, string, string[])>();
        foreach (var list in Fixture()["lists"]!.AsArray())
        {
            var words = list!["words"]!.AsArray().Select(w => (string)w!).ToArray();
            lists.Add(((string)list["name"]!, (string)list["locale"]!, words));
        }
        return lists;
    }

    internal static void CheckFixture()
    {
        var lists = Lists();
        Assert.NotEmpty(lists);
        foreach (var (name, locale, words) in lists)
        {
            Assert.True(words.Length >= 2, $"{name} has too few words.");
            var keys = words.Select(w => SortKeys.Of(w, locale)).ToArray();
            for (var i = 0; i < words.Length; i++)
            {
                Assert.True(keys[i].Length > 0 && keys[i].Length <= SortKeys.MaxLength, $"{name}: '{words[i]}' has an unexpected key length.");
                if (i + 1 < words.Length)
                {
                    Assert.True(string.CompareOrdinal(keys[i], keys[i + 1]) < 0,
                        $"{name}: '{words[i]}' ({keys[i]}) should come before '{words[i + 1]}' ({keys[i + 1]}).");
                }
            }
        }
        var fixture = Fixture();
        foreach (var item in fixture["equivalences"]!.AsArray())
        {
            var locale = (string)item!["locale"]!;
            var text = (string)item["text"]!;
            var sameAs = (string)item["sameAs"]!;
            Assert.True(SortKeys.Of(text, locale) == SortKeys.Of(sameAs, locale),
                $"{locale}: '{text}' and '{sameAs}' should have the same key.");
        }
        foreach (var item in fixture["orders"]!.AsArray())
        {
            var locale = (string)item!["locale"]!;
            var first = (string)item["first"]!;
            var second = (string)item["second"]!;
            Assert.True(string.CompareOrdinal(SortKeys.Of(first, locale), SortKeys.Of(second, locale)) < 0,
                $"{locale}: '{first}' should sort before '{second}'.");
        }
    }

    [Fact]
    public async Task Fixtures_hold_in_invariant_globalization_mode()
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
        {
            start.ArgumentList.Add(typeof(SortingFixtureTests).Assembly.Location);
        }
        start.ArgumentList.Add(Program.InvariantFixturesArgument);
        start.Environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, $"Invariant child exited {process.ExitCode}:\n{await output}\n{await error}");
        Assert.Contains("ok", await output, StringComparison.Ordinal);
    }
}
