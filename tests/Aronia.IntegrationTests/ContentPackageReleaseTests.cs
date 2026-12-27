using System.Text.Json.Nodes;
using Aronia.TestPackageModel;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The check between releases of a content package (docs/spec/10-platform.md#writing-a-content-package): the test
/// model that includes only the package writes its manifest, and the committed manifest of the latest release is the
/// baseline. Removing a field or type that wasn't retired in the release fails.
/// </summary>
public sealed class ContentPackageReleaseTests
{
    private const string Released = "tests/Aronia.TestPackageModel/aronia.schema.released.json";
    private const string Current = "tests/Aronia.TestPackageModel/aronia.schema.json";

    private static string Read(string path) =>
        File.ReadAllText(Path.Combine(ManifestTests.RepositoryRoot(), path)).Replace("\r\n", "\n", StringComparison.Ordinal);

    [Fact]
    public void The_test_packages_current_manifest_only_removes_what_the_release_retired()
    {
        Assert.Empty(ContentPackageReleases.Compare(Read(Released), Read(Current)));
        Assert.Equal(PackageOnlyModel.ManifestJson + "\n", Read(Released));
    }

    [Fact]
    public void A_removed_field_that_wasnt_retired_in_the_release_fails()
    {
        var released = Read(Released);
        var current = JsonNode.Parse(released)!.AsObject();
        var form = current["types"]!.AsArray().Single(t => (string?)t!["key"] == "surveyForm")!;
        form["fields"]!.AsArray().Remove(form["fields"]!.AsArray().Single(f => (string?)f!["key"] == "hint")!);

        var differences = ContentPackageReleases.Compare(released, current.ToJsonString());
        var difference = Assert.Single(differences);
        Assert.Contains("surveyForm.hint", difference, StringComparison.Ordinal);
        Assert.Contains("wasn't retired", difference, StringComparison.Ordinal);
    }

    [Fact]
    public void A_removed_type_that_wasnt_retired_in_the_release_fails_and_a_retired_one_is_allowed()
    {
        var released = Read(Released);
        var current = JsonNode.Parse(released)!.AsObject();
        current["types"]!.AsArray().Remove(current["types"]!.AsArray().Single(t => (string?)t!["key"] == "surveyForm")!);
        Assert.Contains(ContentPackageReleases.Compare(released, current.ToJsonString()),
            d => d.Contains("type 'surveyForm'", StringComparison.Ordinal) && d.Contains("wasn't retired", StringComparison.Ordinal));

        var retired = JsonNode.Parse(released)!.AsObject();
        retired["types"]!.AsArray().Single(t => (string?)t!["key"] == "surveyForm")!["retired"] = true;
        Assert.Empty(ContentPackageReleases.Compare(retired.ToJsonString(), current.ToJsonString()));
    }

    [Fact]
    public void A_retired_field_can_be_removed_and_a_renamed_field_still_counts_as_there()
    {
        var released = JsonNode.Parse(Read(Released))!.AsObject();
        var form = released["types"]!.AsArray().Single(t => (string?)t!["key"] == "surveyForm")!;
        form["fields"]!.AsArray().Single(f => (string?)f!["key"] == "hint")!["retired"] = true;
        var current = released.DeepClone().AsObject();
        var removed = current["types"]!.AsArray().Single(t => (string?)t!["key"] == "surveyForm")!["fields"]!.AsArray();
        removed.Remove(removed.Single(f => (string?)f!["key"] == "hint")!);
        Assert.Empty(ContentPackageReleases.Compare(released.ToJsonString(), current.ToJsonString()));

        var renamedReleased = JsonNode.Parse(Read(Released))!.AsObject();
        var renamedCurrent = JsonNode.Parse(Read(Released))!.AsObject();
        var renamedField = renamedCurrent["types"]!.AsArray().Single(t => (string?)t!["key"] == "surveyForm")!["fields"]!.AsArray()
            .Single(f => (string?)f!["key"] == "hint")!;
        renamedField["key"] = "message";
        renamedField["renamedFrom"] = new JsonArray("hint");
        Assert.Empty(ContentPackageReleases.Compare(renamedReleased.ToJsonString(), renamedCurrent.ToJsonString()));
    }
}
