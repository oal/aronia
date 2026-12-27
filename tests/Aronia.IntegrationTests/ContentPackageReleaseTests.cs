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


    private static JsonObject Clone(string path) => JsonNode.Parse(Read(path))!.AsObject();

    private static JsonObject TypeOf(JsonObject manifest, string key) =>
        (JsonObject)manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == key)!;

    private static JsonObject Field(JsonObject manifest, string typeKey, string fieldKey) =>
        (JsonObject)TypeOf(manifest, typeKey)["fields"]!.AsArray().Single(f => (string?)f!["key"] == fieldKey)!;

    private static void AddField(JsonObject manifest, string typeKey, string json) =>
        TypeOf(manifest, typeKey)["fields"]!.AsArray().Add(JsonNode.Parse(json)!);

    [Fact]
    public void An_empty_baseline_or_current_manifest_says_what_to_do()
    {
        var released = Read(Released);
        var missing = Assert.Throws<ArgumentException>(() => ContentPackageReleases.Compare(" ", released));
        Assert.Contains("missing or empty", missing.Message, StringComparison.Ordinal);
        Assert.Contains("first release", missing.Message, StringComparison.Ordinal);
        Assert.Contains("baseline", missing.Message, StringComparison.Ordinal);

        var current = Assert.Throws<ArgumentException>(() => ContentPackageReleases.Compare(released, ""));
        Assert.Contains("current manifest", current.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_changed_type_or_field_kind_fails()
    {
        var current = Clone(Current);
        TypeOf(current, "surveyForm")["kind"] = "component";
        Assert.Contains(ContentPackageReleases.Compare(Read(Released), current.ToJsonString()),
            d => d.Contains("type 'surveyForm' changed kind from entry to component", StringComparison.Ordinal));

        current = Clone(Current);
        Field(current, "surveyForm", "hint")["kind"] = "number";
        Assert.Contains(ContentPackageReleases.Compare(Read(Released), current.ToJsonString()),
            d => d.Contains("field 'surveyForm.hint' changed kind from text to number", StringComparison.Ordinal));
    }

    [Fact]
    public void A_field_that_became_required_or_a_new_required_field_without_default_fails()
    {
        var current = Clone(Current);
        Field(current, "surveyForm", "hint")["required"] = true;
        Assert.Contains(ContentPackageReleases.Compare(Read(Released), current.ToJsonString()),
            d => d.Contains("field 'surveyForm.hint' became required", StringComparison.Ordinal));

        current = Clone(Current);
        AddField(current, "surveyForm", """
            {
              "key": "extra", "kind": "text", "format": null, "required": true, "nullable": false, "localized": false,
              "default": null, "constraints": {}, "builtIn": false
            }
            """);
        Assert.Contains(ContentPackageReleases.Compare(Read(Released), current.ToJsonString()),
            d => d.Contains("field 'surveyForm.extra' is new and required without a default", StringComparison.Ordinal));

        Field(current, "surveyForm", "extra")["default"] = "x";
        Assert.Empty(ContentPackageReleases.Compare(Read(Released), current.ToJsonString()));

        current = Clone(Current);
        AddField(current, "surveyForm", """
            {
              "key": "optional", "kind": "text", "format": null, "required": false, "nullable": false, "localized": false,
              "default": null, "constraints": {}, "builtIn": false
            }
            """);
        Assert.Empty(ContentPackageReleases.Compare(Read(Released), current.ToJsonString()));
    }

    [Fact]
    public void Narrowed_reference_targets_or_components_fail()
    {
        var released = Clone(Current);
        var current = Clone(Current);
        Field(released, "surveyForm", "inputs")["components"]!.AsArray().Add("surveyOther");
        Assert.Contains(ContentPackageReleases.Compare(released.ToJsonString(), current.ToJsonString()),
            d => d.Contains("field 'surveyForm.inputs' stopped allowing component type(s) surveyOther", StringComparison.Ordinal));

        released = Clone(Current);
        current = Clone(Current);
        AddField(released, "surveyForm", """
            {
              "key": "owner", "kind": "ref", "format": null, "required": false, "nullable": true, "localized": false,
              "default": null, "constraints": {}, "builtIn": false, "targets": ["surveyForm", "surveyText"]
            }
            """);
        AddField(current, "surveyForm", """
            {
              "key": "owner", "kind": "ref", "format": null, "required": false, "nullable": true, "localized": false,
              "default": null, "constraints": {}, "builtIn": false, "targets": ["surveyForm"]
            }
            """);
        Assert.Contains(ContentPackageReleases.Compare(released.ToJsonString(), current.ToJsonString()),
            d => d.Contains("field 'surveyForm.owner' stopped allowing reference target(s) surveyText", StringComparison.Ordinal));
    }

    [Fact]
    public void Turning_matched_or_matched_invariant_on_fails()
    {
        var current = Clone(Current);
        Field(current, "surveyForm", "hint")["matched"] = true;
        Assert.Contains(ContentPackageReleases.Compare(Read(Released), current.ToJsonString()),
            d => d.Contains("field 'surveyForm.hint' turned [Matched] on", StringComparison.Ordinal));

        current = Clone(Current);
        Field(current, "surveyForm", "tags")["matchedInvariant"] = true;
        Assert.Contains(ContentPackageReleases.Compare(Read(Released), current.ToJsonString()),
            d => d.Contains("field 'surveyForm.tags' turned [MatchedInvariant] on", StringComparison.Ordinal));
    }

    [Fact]
    public void Removing_a_plain_object_or_enum_needs_its_holding_fields_retired_or_gone_in_a_permitted_way()
    {
        var current = Clone(Current);
        current["objects"] = new JsonArray();
        var differences = ContentPackageReleases.Compare(Read(Released), current.ToJsonString());
        Assert.Contains(differences, d => d.Contains("plain object 'SurveyMeta' is gone", StringComparison.Ordinal));

        var released = Clone(Current);
        current = Clone(Current);
        current["objects"] = new JsonArray();
        var fields = TypeOf(current, "surveyForm")["fields"]!.AsArray();
        fields.Remove(fields.Single(f => (string?)f!["key"] == "meta")!);
        differences = ContentPackageReleases.Compare(released.ToJsonString(), current.ToJsonString());
        Assert.Contains(differences, d => d.Contains("plain object 'SurveyMeta' is gone", StringComparison.Ordinal));
        Assert.Contains(differences, d => d.Contains("field 'surveyForm.meta' is gone", StringComparison.Ordinal));

        released = Clone(Current);
        Field(released, "surveyForm", "meta")["retired"] = true;
        Assert.Empty(ContentPackageReleases.Compare(released.ToJsonString(), current.ToJsonString()));

        current = Clone(Current);
        current["enums"] = new JsonArray();
        differences = ContentPackageReleases.Compare(Read(Released), current.ToJsonString());
        Assert.Contains(differences, d => d.Contains("enum 'SurveyTone' is gone", StringComparison.Ordinal));

        released = Clone(Current);
        Field(released, "surveyForm", "tone")["retired"] = true;
        fields = TypeOf(current, "surveyForm")["fields"]!.AsArray();
        fields.Remove(fields.Single(f => (string?)f!["key"] == "tone")!);
        current["enums"] = new JsonArray();
        Assert.Empty(ContentPackageReleases.Compare(released.ToJsonString(), current.ToJsonString()));

        released = Clone(Current);
        TypeOf(released, "surveyForm")["retired"] = true;
        current = Clone(Current);
        var types = current["types"]!.AsArray();
        types.Remove(types.Single(t => (string?)t!["key"] == "surveyForm")!);
        current["objects"] = new JsonArray();
        Assert.Empty(ContentPackageReleases.Compare(released.ToJsonString(), current.ToJsonString()));
    }

    [Fact]
    public void Removing_an_enum_member_needs_renamed_from()
    {
        var current = Clone(Current);
        var tone = current["enums"]!.AsArray().Single(e => (string?)e!["name"] == "SurveyTone")!;
        tone["values"]!.AsArray().Remove(tone["values"]!.AsArray().Single(v => (string?)v == "plain")!);
        Assert.Contains(ContentPackageReleases.Compare(Read(Released), current.ToJsonString()),
            d => d.Contains("enum member 'SurveyTone.plain' is gone", StringComparison.Ordinal));

        current = Clone(Current);
        tone = current["enums"]!.AsArray().Single(e => (string?)e!["name"] == "SurveyTone")!;
        tone["values"] = new JsonArray("friendly", "formal");
        tone["renamedFrom"] = JsonNode.Parse("""{ "formal": ["plain"] }""")!;
        Assert.Empty(ContentPackageReleases.Compare(Read(Released), current.ToJsonString()));
    }

    [Fact]
    public void A_changed_key_needs_renamed_from()
    {
        var released = Clone(Current);
        var current = Clone(Current);
        Field(current, "surveyForm", "hint")["key"] = "message";
        Assert.Contains(ContentPackageReleases.Compare(released.ToJsonString(), current.ToJsonString()),
            d => d.Contains("field 'surveyForm.hint' is gone and wasn't retired or renamed with [RenamedFrom]", StringComparison.Ordinal));

        current = Clone(Current);
        var message = Field(current, "surveyForm", "hint");
        message["key"] = "message";
        message["renamedFrom"] = new JsonArray("hint");
        Assert.Empty(ContentPackageReleases.Compare(released.ToJsonString(), current.ToJsonString()));

        current = Clone(Current);
        TypeOf(current, "surveyForm")["key"] = "surveyFormV2";
        Assert.Contains(ContentPackageReleases.Compare(released.ToJsonString(), current.ToJsonString()),
            d => d.Contains("type 'surveyForm' is gone and wasn't retired or renamed with [RenamedFrom]", StringComparison.Ordinal));

        current = Clone(Current);
        var renamed = TypeOf(current, "surveyForm");
        renamed["key"] = "surveyFormV2";
        renamed["renamedFrom"] = new JsonArray("surveyForm");
        Assert.Empty(ContentPackageReleases.Compare(released.ToJsonString(), current.ToJsonString()));
    }
}
