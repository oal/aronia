using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The check between releases of a content package (docs/spec/10-platform.md#writing-a-content-package): the test
/// model that includes only the package writes its manifest, and the committed manifest of the latest release is the
/// baseline. The check plans the two manifests with <see cref="Aronia.Schema.SchemaPlanner"/>.
/// </summary>
public sealed class ContentPackageReleaseTests
{
    private const string Released = "tests/Aronia.TestPackageModel/aronia.schema.released.json";
    private const string Current = "tests/Aronia.TestPackageModel/aronia.schema.json";

    private static string Read(string path) =>
        File.ReadAllText(Path.Combine(ManifestTests.RepositoryRoot(), path)).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static JsonObject Clone(string path) => JsonNode.Parse(Read(path))!.AsObject();

    private static JsonObject WithHash(JsonObject manifest)
    {
        manifest.Remove("hash");
        manifest["hash"] = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
        return manifest;
    }

    private static IReadOnlyList<string> Compare(JsonObject released, JsonObject current) =>
        ContentPackageReleases.Compare(WithHash(released).ToJsonString(), WithHash(current).ToJsonString());

    private static JsonObject TypeOf(JsonObject manifest, string key) =>
        (JsonObject)manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == key)!;

    private static JsonObject Field(JsonObject manifest, string typeKey, string fieldKey) =>
        (JsonObject)TypeOf(manifest, typeKey)["fields"]!.AsArray().Single(f => (string?)f!["key"] == fieldKey)!;

    private static void AddField(JsonObject manifest, string typeKey, string json) =>
        TypeOf(manifest, typeKey)["fields"]!.AsArray().Add(JsonNode.Parse(json)!);

    private static JsonObject AddComponentType(JsonObject manifest, string from, string key, string name)
    {
        var copy = TypeOf(manifest, from).DeepClone().AsObject();
        copy["key"] = key;
        copy["name"] = name;
        manifest["types"]!.AsArray().Add(copy);
        return copy;
    }

    [Fact]
    public void The_test_packages_current_manifest_only_removes_what_the_release_retired()
    {
        Assert.Empty(ContentPackageReleases.Compare(Read(Released), Read(Current)));
    }

    /// <summary>
    /// The baseline is the manifest of the latest release with the forms package. A release copies
    /// <c>aronia.schema.json</c> over it.
    /// </summary>
    [Fact]
    public void The_forms_packages_current_manifest_only_removes_what_the_release_retired()
    {
        Assert.Empty(ContentPackageReleases.Compare(
            Read("tests/Aronia.FormsPackageModel/aronia.schema.released.json"),
            Read("tests/Aronia.FormsPackageModel/aronia.schema.json")));
    }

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
    public void A_removed_field_that_wasnt_retired_in_the_release_fails()
    {
        var released = Clone(Released);
        var current = Clone(Released);
        var fields = TypeOf(current, "surveyForm")["fields"]!.AsArray();
        fields.Remove(fields.Single(f => (string?)f!["key"] == "hint")!);

        var differences = Compare(released, current);
        var difference = Assert.Single(differences);
        Assert.Contains("surveyForm.hint", difference, StringComparison.Ordinal);
        Assert.Contains("Retired", difference, StringComparison.Ordinal);
    }

    [Fact]
    public void A_removed_type_that_wasnt_retired_in_the_release_fails_and_a_retired_one_is_allowed()
    {
        var released = Clone(Released);
        var current = Clone(Released);
        current["types"]!.AsArray().Remove(TypeOf(current, "surveyForm"));
        Assert.Contains(Compare(released, current),
            d => d.Contains("type 'surveyForm'", StringComparison.Ordinal) && d.Contains("Retired", StringComparison.Ordinal));

        var retired = Clone(Released);
        TypeOf(retired, "surveyForm")["retired"] = true;
        Assert.Empty(Compare(retired, current));
    }

    [Fact]
    public void A_retired_field_can_be_removed_and_a_renamed_field_still_counts_as_there()
    {
        var released = Clone(Released);
        Field(released, "surveyForm", "hint")["retired"] = true;
        var current = released.DeepClone().AsObject();
        var removed = TypeOf(current, "surveyForm")["fields"]!.AsArray();
        removed.Remove(removed.Single(f => (string?)f!["key"] == "hint")!);
        Assert.Empty(Compare(released, current));

        var renamedReleased = Clone(Released);
        var renamedCurrent = Clone(Released);
        var renamedField = Field(renamedCurrent, "surveyForm", "hint");
        renamedField["key"] = "message";
        renamedField["renamedFrom"] = new JsonArray("hint");
        Assert.Empty(Compare(renamedReleased, renamedCurrent));
    }

    [Fact]
    public void A_changed_type_or_field_kind_fails()
    {
        var current = Clone(Current);
        TypeOf(current, "surveyForm")["kind"] = "component";
        Assert.Contains(Compare(Clone(Released), current),
            d => d.Contains("type 'surveyForm'", StringComparison.Ordinal) && d.Contains("entry to component", StringComparison.Ordinal));

        current = Clone(Current);
        Field(current, "surveyForm", "hint")["kind"] = "number";
        Field(current, "surveyForm", "hint")["format"] = "int32";
        Assert.Contains(Compare(Clone(Released), current),
            d => d.Contains("field 'surveyForm.hint'", StringComparison.Ordinal) && d.Contains("text to number", StringComparison.Ordinal));
    }

    [Fact]
    public void A_field_that_became_required_or_a_new_required_field_without_default_fails()
    {
        var current = Clone(Current);
        Field(current, "surveyForm", "hint")["required"] = true;
        Assert.Contains(Compare(Clone(Released), current),
            d => d.Contains("field 'surveyForm.hint'", StringComparison.Ordinal) && d.Contains("required", StringComparison.Ordinal));

        current = Clone(Current);
        AddField(current, "surveyForm", """
            {
              "key": "extra", "kind": "text", "format": null, "required": true, "nullable": false, "localized": false,
              "default": null, "constraints": {}, "builtIn": false
            }
            """);
        Assert.Contains(Compare(Clone(Released), current),
            d => d.Contains("field 'surveyForm.extra' is new and required without a default", StringComparison.Ordinal));

        Field(current, "surveyForm", "extra")["default"] = "x";
        Assert.Empty(Compare(Clone(Released), current));

        current = Clone(Current);
        AddField(current, "surveyForm", """
            {
              "key": "optional", "kind": "text", "format": null, "required": false, "nullable": false, "localized": false,
              "default": null, "constraints": {}, "builtIn": false
            }
            """);
        Assert.Empty(Compare(Clone(Released), current));
    }

    [Fact]
    public void Narrowed_reference_targets_or_components_fail()
    {
        var released = Clone(Current);
        var current = Clone(Current);
        AddComponentType(released, "surveyText", "surveyOther", "SurveyOther");
        AddComponentType(current, "surveyText", "surveyOther", "SurveyOther");
        Field(released, "surveyForm", "inputs")["components"]!.AsArray().Add("surveyOther");
        Assert.Contains(Compare(released, current),
            d => d.Contains("field 'surveyForm.inputs'", StringComparison.Ordinal) && d.Contains("surveyOther", StringComparison.Ordinal) && d.Contains("narrowing", StringComparison.Ordinal));

        released = Clone(Current);
        current = Clone(Current);
        var answer = Clone(Current);
        TypeOf(answer, "surveyForm")["key"] = "surveyAnswer";
        TypeOf(answer, "surveyAnswer")["name"] = "SurveyAnswer";
        released["types"]!.AsArray().Add(TypeOf(answer, "surveyAnswer").DeepClone());
        current["types"]!.AsArray().Add(TypeOf(answer, "surveyAnswer").DeepClone());
        AddField(released, "surveyForm", """
            {
              "key": "owner", "kind": "ref", "format": null, "required": false, "nullable": true, "localized": false,
              "default": null, "constraints": {}, "builtIn": false, "targets": ["surveyForm", "surveyAnswer"]
            }
            """);
        AddField(current, "surveyForm", """
            {
              "key": "owner", "kind": "ref", "format": null, "required": false, "nullable": true, "localized": false,
              "default": null, "constraints": {}, "builtIn": false, "targets": ["surveyForm"]
            }
            """);
        Assert.Contains(Compare(released, current),
            d => d.Contains("field 'surveyForm.owner'", StringComparison.Ordinal) && d.Contains("surveyAnswer", StringComparison.Ordinal) && d.Contains("narrowing", StringComparison.Ordinal));
    }

    [Fact]
    public void Turning_matched_on_fails_and_matched_invariant_without_a_matched_list_is_accepted()
    {
        var current = Clone(Current);
        Field(current, "surveyForm", "inputs")["matched"] = true;
        Assert.Contains(Compare(Clone(Released), current),
            d => d.Contains("surveyForm.inputs", StringComparison.Ordinal) && d.Contains("[Matched]", StringComparison.Ordinal));

        current = Clone(Current);
        Field(current, "surveyForm", "tags")["matchedInvariant"] = true;
        Assert.Empty(Compare(Clone(Released), current));
    }

    [Fact]
    public void Removing_a_plain_object_or_enum_needs_its_holding_fields_retired_or_gone_in_a_permitted_way()
    {
        var released = Clone(Current);
        var current = Clone(Current);
        current["objects"] = new JsonArray();
        var fields = TypeOf(current, "surveyForm")["fields"]!.AsArray();
        fields.Remove(fields.Single(f => (string?)f!["key"] == "meta")!);
        var differences = Compare(released, current);
        Assert.Contains(differences, d => d.Contains("surveyForm.meta", StringComparison.Ordinal) && d.Contains("destructive", StringComparison.Ordinal));

        released = Clone(Current);
        current = Clone(Current);
        Field(released, "surveyForm", "meta")["retired"] = true;
        fields = TypeOf(current, "surveyForm")["fields"]!.AsArray();
        fields.Remove(fields.Single(f => (string?)f!["key"] == "meta")!);
        current["objects"] = new JsonArray();
        Assert.Empty(Compare(released, current));

        released = Clone(Current);
        current = Clone(Current);
        current["enums"] = new JsonArray();
        fields = TypeOf(current, "surveyForm")["fields"]!.AsArray();
        fields.Remove(fields.Single(f => (string?)f!["key"] == "tone")!);
        differences = Compare(released, current);
        Assert.Contains(differences, d => d.Contains("surveyForm.tone", StringComparison.Ordinal) && d.Contains("destructive", StringComparison.Ordinal));

        released = Clone(Current);
        current = Clone(Current);
        Field(released, "surveyForm", "tone")["retired"] = true;
        fields = TypeOf(current, "surveyForm")["fields"]!.AsArray();
        fields.Remove(fields.Single(f => (string?)f!["key"] == "tone")!);
        current["enums"] = new JsonArray();
        Assert.Empty(Compare(released, current));
    }

    [Fact]
    public void Removing_an_enum_member_needs_renamed_from()
    {
        var current = Clone(Current);
        var tone = current["enums"]!.AsArray().Single(e => (string?)e!["name"] == "SurveyTone")!;
        tone["values"]!.AsArray().Remove(tone["values"]!.AsArray().Single(v => (string?)v == "plain")!);
        Assert.Contains(Compare(Clone(Released), current),
            d => d.Contains("surveyForm.tone", StringComparison.Ordinal) && d.Contains("plain", StringComparison.Ordinal) && d.Contains("[RenamedFrom]", StringComparison.Ordinal));

        current = Clone(Current);
        tone = current["enums"]!.AsArray().Single(e => (string?)e!["name"] == "SurveyTone")!;
        tone["values"] = new JsonArray("friendly", "formal");
        tone["renamedFrom"] = JsonNode.Parse("""{ "formal": ["plain"] }""")!;
        Assert.Empty(Compare(Clone(Released), current));
    }

    [Fact]
    public void A_changed_key_needs_renamed_from()
    {
        var released = Clone(Current);
        var current = Clone(Current);
        Field(current, "surveyForm", "hint")["key"] = "message";
        Assert.Contains(Compare(released, current),
            d => d.Contains("field 'surveyForm.hint'", StringComparison.Ordinal) && d.Contains("RenamedFrom", StringComparison.Ordinal));

        current = Clone(Current);
        var message = Field(current, "surveyForm", "hint");
        message["key"] = "message";
        message["renamedFrom"] = new JsonArray("hint");
        Assert.Empty(Compare(released, current));

        current = Clone(Current);
        TypeOf(current, "surveyForm")["key"] = "surveyFormV2";
        Assert.Contains(Compare(released, current),
            d => d.Contains("type 'surveyForm'", StringComparison.Ordinal) && d.Contains("destructive", StringComparison.Ordinal));

        current = Clone(Current);
        var renamed = TypeOf(current, "surveyForm");
        renamed["key"] = "surveyFormV2";
        renamed["renamedFrom"] = new JsonArray("surveyForm");
        Assert.Empty(Compare(released, current));
    }

    [Fact]
    public void A_localized_field_cannot_become_invariant()
    {
        var released = Clone(Current);
        TypeOf(released, "surveyForm")["localized"] = true;
        Field(released, "surveyForm", "hint")["localized"] = true;
        var current = released.DeepClone().AsObject();
        Field(current, "surveyForm", "hint")["localized"] = false;
        Assert.Contains(Compare(released, current),
            d => d.Contains("surveyForm.hint", StringComparison.Ordinal) && d.Contains("invariant", StringComparison.Ordinal));
    }

    [Fact]
    public void Renaming_a_field_and_giving_its_key_to_a_new_field_in_one_release_fails()
    {
        var released = Clone(Current);
        var current = Clone(Current);
        var message = Field(current, "surveyForm", "hint");
        message["key"] = "message";
        message["renamedFrom"] = new JsonArray("hint");
        AddField(current, "surveyForm", """
            {
              "key": "hint", "kind": "text", "format": null, "required": false, "nullable": false, "localized": false,
              "default": null, "constraints": {}, "builtIn": false
            }
            """);
        Assert.Contains(Compare(released, current),
            d => d.Contains("surveyForm.hint", StringComparison.Ordinal) && d.Contains("surveyForm.message", StringComparison.Ordinal) && d.Contains("unsupported", StringComparison.Ordinal));
    }

    [Fact]
    public void Merging_two_fields_with_renamed_from_fails()
    {
        var released = Clone(Current);
        var hint2 = Field(released, "surveyForm", "hint").DeepClone().AsObject();
        hint2["key"] = "hint2";
        TypeOf(released, "surveyForm")["fields"]!.AsArray().Add(hint2);
        var current = Clone(Current);
        var message = Field(current, "surveyForm", "hint");
        message["key"] = "message";
        message["renamedFrom"] = new JsonArray("hint", "hint2");
        Assert.Contains(Compare(released, current),
            d => d.Contains("surveyForm.hint2", StringComparison.Ordinal) && d.Contains("destructive", StringComparison.Ordinal));
    }

    [Fact]
    public void Merging_two_types_with_renamed_from_fails()
    {
        var released = Clone(Current);
        var other = TypeOf(released, "surveyForm").DeepClone().AsObject();
        other["key"] = "surveyOther";
        other["name"] = "SurveyOther";
        other.Remove("labels");
        released["types"]!.AsArray().Add(other);
        var current = Clone(Current);
        var merged = TypeOf(current, "surveyForm");
        merged["key"] = "surveyMerged";
        merged["name"] = "SurveyMerged";
        merged["renamedFrom"] = new JsonArray("surveyForm", "surveyOther");
        Assert.Contains(Compare(released, current),
            d => d.Contains("surveyOther", StringComparison.Ordinal) && d.Contains("destructive", StringComparison.Ordinal));
    }

    [Fact]
    public void Moving_a_field_to_another_plain_object_class_while_the_old_class_stays_fails()
    {
        var released = Clone(Current);
        var current = Clone(Current);
        var otherMeta = JsonNode.Parse("""
            {
              "name": "OtherMeta",
              "fields": [
                { "key": "note", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }
              ]
            }
            """)!.AsObject();
        current["objects"]!.AsArray().Add(otherMeta);
        Field(current, "surveyForm", "meta")["object"] = "OtherMeta";
        AddField(released, "surveyForm", """
            {
              "key": "kept", "kind": "object", "format": null, "required": false, "nullable": true, "localized": false,
              "default": null, "constraints": {}, "builtIn": false, "object": "SurveyMeta"
            }
            """);
        AddField(current, "surveyForm", """
            {
              "key": "kept", "kind": "object", "format": null, "required": false, "nullable": true, "localized": false,
              "default": null, "constraints": {}, "builtIn": false, "object": "SurveyMeta"
            }
            """);
        Assert.Contains(Compare(released, current),
            d => d.Contains("field 'OtherMeta.source'", StringComparison.Ordinal) && d.Contains("destructive", StringComparison.Ordinal));
    }

    [Fact]
    public void Removing_visibility_from_a_field_fails()
    {
        var released = Clone(Current);
        Field(released, "surveyForm", "hint")["visibility"] = new JsonArray("members");
        var current = released.DeepClone().AsObject();
        Field(current, "surveyForm", "hint").AsObject().Remove("visibility");
        Assert.Contains(Compare(released, current),
            d => d.Contains("surveyForm.hint", StringComparison.Ordinal) && d.Contains("destructive", StringComparison.Ordinal));
    }

    [Fact]
    public void Making_a_type_a_singleton_fails()
    {
        var released = Clone(Current);
        var current = Clone(Current);
        TypeOf(current, "surveyForm")["singleton"] = true;
        Assert.Contains(Compare(released, current),
            d => d.Contains("surveyForm", StringComparison.Ordinal) && d.Contains("singleton", StringComparison.Ordinal));
    }

    [Fact]
    public void Removing_a_component_type_the_release_had_retired_is_allowed()
    {
        var released = Clone(Current);
        AddComponentType(released, "surveyText", "surveyNote", "SurveyNote");
        Field(released, "surveyForm", "inputs")["components"] = new JsonArray("surveyText", "surveyNote");
        TypeOf(released, "surveyText")["retired"] = true;
        var current = released.DeepClone().AsObject();
        current["types"]!.AsArray().Remove(TypeOf(current, "surveyText"));
        Field(current, "surveyForm", "inputs")["components"] = new JsonArray("surveyNote");
        Assert.Empty(Compare(released, current));
    }

    [Fact]
    public void Renaming_a_plain_object_or_enum_class_with_the_same_content_is_allowed()
    {
        var released = Clone(Current);
        var current = Clone(Current);
        var meta = current["objects"]!.AsArray().Single(o => (string?)o!["name"] == "SurveyMeta")!;
        meta["name"] = "SurveyInfo";
        Field(current, "surveyForm", "meta")["object"] = "SurveyInfo";
        var tone = current["enums"]!.AsArray().Single(e => (string?)e!["name"] == "SurveyTone")!;
        tone["name"] = "SurveyMood";
        Field(current, "surveyForm", "tone")["enum"] = "SurveyMood";
        Assert.Empty(Compare(released, current));
    }

    [Fact]
    public void Adding_a_component_type_or_an_enum_member_isnt_narrowing()
    {
        var current = Clone(Current);
        AddComponentType(current, "surveyText", "surveyOther", "SurveyOther");
        Field(current, "surveyForm", "inputs")["components"]!.AsArray().Add("surveyOther");
        Assert.Empty(Compare(Clone(Released), current));

        current = Clone(Current);
        var tone = current["enums"]!.AsArray().Single(e => (string?)e!["name"] == "SurveyTone")!;
        tone["values"]!.AsArray().Add("formal");
        Assert.Empty(Compare(Clone(Released), current));
    }

    [Fact]
    public void Dropping_RenamedFrom_after_a_rename_isnt_narrowing()
    {
        var released = Clone(Current);
        var current = Clone(Current);
        foreach (var manifest in new[] { released, current })
        {
            var renamed = Field(manifest, "surveyForm", "hint");
            renamed["key"] = "message";
            renamed["renamedFrom"] = new JsonArray("hint");
        }
        Field(current, "surveyForm", "message").Remove("renamedFrom");
        Assert.Empty(Compare(released, current));

        released = Clone(Current);
        current = Clone(Current);
        foreach (var manifest in new[] { released, current })
        {
            var renamed = TypeOf(manifest, "surveyForm");
            renamed["key"] = "surveyFormV2";
            renamed["renamedFrom"] = new JsonArray("surveyForm");
        }
        TypeOf(current, "surveyFormV2").Remove("renamedFrom");
        Assert.Empty(Compare(released, current));
    }

    [Fact]
    public void Allowing_null_isnt_narrowing_but_disallowing_it_is()
    {
        var current = Clone(Current);
        Field(current, "surveyForm", "hint")["nullable"] = true;
        Assert.Empty(Compare(Clone(Released), current));

        var released = Clone(Current);
        Field(released, "surveyForm", "hint")["nullable"] = true;
        var disallowed = released.DeepClone().AsObject();
        Field(disallowed, "surveyForm", "hint")["nullable"] = false;
        Assert.Contains(Compare(released, disallowed),
            d => d.Contains("field 'surveyForm.hint'", StringComparison.Ordinal) && d.Contains("null", StringComparison.Ordinal) && d.Contains("narrowing", StringComparison.Ordinal));
    }

    [Fact]
    public void A_retired_component_type_that_goes_away_doesnt_hide_another_narrowing_of_the_same_field()
    {
        var released = Clone(Current);
        AddComponentType(released, "surveyText", "surveyRetired", "SurveyRetired");
        AddComponentType(released, "surveyText", "surveyOther", "SurveyOther");
        Field(released, "surveyForm", "inputs")["components"] = new JsonArray("surveyText", "surveyRetired", "surveyOther");
        TypeOf(released, "surveyRetired")["retired"] = true;

        var current = released.DeepClone().AsObject();
        current["types"]!.AsArray().Remove(TypeOf(current, "surveyRetired"));
        Field(current, "surveyForm", "inputs")["components"] = new JsonArray("surveyText");
        var difference = Assert.Single(Compare(released, current));
        Assert.Contains("field 'surveyForm.inputs'", difference, StringComparison.Ordinal);
        Assert.Contains("surveyOther", difference, StringComparison.Ordinal);
        Assert.Contains("narrowing", difference, StringComparison.Ordinal);
        Assert.DoesNotContain("surveyRetired", difference, StringComparison.Ordinal);
    }

    [Fact]
    public void A_new_required_field_without_a_default_on_a_plain_object_fails()
    {
        var current = Clone(Current);
        var meta = current["objects"]!.AsArray().Single(o => (string?)o!["name"] == "SurveyMeta")!;
        var fields = meta["fields"]!.AsArray();
        fields.Add(JsonNode.Parse("""
            {
              "key": "extra", "kind": "text", "format": null, "required": true, "nullable": false, "localized": false,
              "default": null, "constraints": {}, "builtIn": false
            }
            """)!);
        Assert.Contains(Compare(Clone(Released), current),
            d => d.Contains("field 'SurveyMeta.extra' is new and required without a default", StringComparison.Ordinal));

        ((JsonObject)fields.Single(f => (string?)f!["key"] == "extra")!)["default"] = "x";
        Assert.Empty(Compare(Clone(Released), current));
    }

    private static string ObjectField(string key, string objectName) => $$"""
        {
          "key": "{{key}}", "kind": "object", "format": null, "required": false, "nullable": true, "localized": false,
          "default": null, "constraints": {}, "builtIn": false, "object": "{{objectName}}"
        }
        """;

    private static (JsonObject Released, JsonObject Current) TwoObjectsBecomeOne(string alphaFields, string betaFields, string? enums = null)
    {
        var released = Clone(Current);
        var current = Clone(Current);
        if (enums is not null)
        {
            released["enums"] = JsonNode.Parse(enums)!;
            current["enums"] = JsonNode.Parse(enums)!;
        }
        foreach (var manifest in new[] { released, current })
        {
            AddField(manifest, "surveyForm", ObjectField("one", "Alpha"));
            manifest["objects"]!.AsArray().Add(JsonNode.Parse($$"""
                { "name": "Alpha", "fields": [{{alphaFields}}] }
                """)!);
        }
        AddField(released, "surveyForm", ObjectField("two", "Beta"));
        AddField(current, "surveyForm", ObjectField("two", "Alpha"));
        released["objects"]!.AsArray().Add(JsonNode.Parse($$"""
            { "name": "Beta", "fields": [{{betaFields}}] }
            """)!);
        return (released, current);
    }

    [Fact]
    public void A_required_field_on_a_merged_plain_object_missing_from_the_other_class_is_reported()
    {
        var (released, current) = TwoObjectsBecomeOne("""
            { "key": "extra", "kind": "text", "format": null, "required": true, "nullable": false, "localized": false, "default": null, "constraints": {}, "builtIn": false }
            """, "");
        var difference = Assert.Single(Compare(released, current));
        Assert.Contains("field 'Alpha.extra' is new and required without a default", difference, StringComparison.Ordinal);
    }

    [Fact]
    public void An_enum_member_on_a_merged_plain_object_missing_from_the_other_class_is_reported()
    {
        var (released, current) = TwoObjectsBecomeOne("""
            { "key": "tone", "kind": "enum", "format": null, "required": false, "nullable": false, "localized": false, "default": "friendly", "constraints": {}, "builtIn": false, "enum": "AlphaTone" }
            """, """
            { "key": "tone", "kind": "enum", "format": null, "required": false, "nullable": false, "localized": false, "default": "friendly", "constraints": {}, "builtIn": false, "enum": "BetaTone" }
            """, """
            [
              { "name": "SurveyTone", "values": ["plain", "friendly"] },
              { "name": "AlphaTone", "values": ["friendly"] },
              { "name": "BetaTone", "values": ["friendly", "plain"] }
            ]
            """);
        var difference = Assert.Single(Compare(released, current));
        Assert.Contains("field 'Alpha.tone'", difference, StringComparison.Ordinal);
        Assert.Contains("plain", difference, StringComparison.Ordinal);
        Assert.Contains("narrowing", difference, StringComparison.Ordinal);
    }

    [Fact]
    public void A_nullable_field_on_a_merged_plain_object_disallowed_by_the_other_class_is_reported()
    {
        var (released, current) = TwoObjectsBecomeOne("""
            { "key": "note", "kind": "text", "format": null, "required": false, "nullable": false, "localized": false, "default": null, "constraints": {}, "builtIn": false }
            """, """
            { "key": "note", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }
            """);
        var difference = Assert.Single(Compare(released, current));
        Assert.Contains("field 'Alpha.note'", difference, StringComparison.Ordinal);
        Assert.Contains("null", difference, StringComparison.Ordinal);
        Assert.Contains("narrowing", difference, StringComparison.Ordinal);
    }

    [Fact]
    public void One_reported_field_doesnt_hide_narrowing_on_another_field_of_the_same_type()
    {
        var current = Clone(Current);
        Field(current, "surveyForm", "hint")["required"] = true;
        current["enums"]!.AsArray().Single(e => (string?)e!["name"] == "SurveyTone")!["values"] = new JsonArray("friendly");
        var differences = Compare(Clone(Released), current);
        Assert.Equal(2, differences.Count);
        Assert.Contains(differences, d => d.Contains("surveyForm.hint", StringComparison.Ordinal) && d.Contains("required", StringComparison.Ordinal));
        Assert.Contains(differences, d => d.Contains("surveyForm.tone", StringComparison.Ordinal) && d.Contains("narrowing", StringComparison.Ordinal) && d.Contains("plain", StringComparison.Ordinal));
    }

    [Fact]
    public void One_reported_field_doesnt_hide_narrowing_on_another_field_of_the_same_plain_object()
    {
        var released = Clone(Current);
        var current = Clone(Current);
        foreach (var manifest in new[] { released, current })
        {
            manifest["enums"]!.AsArray().Add(JsonNode.Parse("""{ "name": "ObjectTone", "values": ["plain", "friendly"] }""")!);
            var fields = manifest["objects"]!.AsArray().Single(o => (string?)o!["name"] == "SurveyMeta")!["fields"]!.AsArray();
            fields.Add(JsonNode.Parse("""
                { "key": "tone", "kind": "enum", "format": null, "required": false, "nullable": false, "localized": false, "default": "friendly", "constraints": {}, "builtIn": false, "enum": "ObjectTone" }
                """)!);
        }
        var metaFields = current["objects"]!.AsArray().Single(o => (string?)o!["name"] == "SurveyMeta")!["fields"]!.AsArray();
        ((JsonObject)metaFields.Single(f => (string?)f!["key"] == "source")!)["required"] = true;
        ((JsonObject)metaFields.Single(f => (string?)f!["key"] == "source")!)["nullable"] = false;
        current["enums"]!.AsArray().Single(e => (string?)e!["name"] == "ObjectTone")!["values"] = new JsonArray("friendly");
        var differences = Compare(released, current);
        Assert.Equal(2, differences.Count);
        Assert.Contains(differences, d => d.Contains("SurveyMeta.source", StringComparison.Ordinal) && d.Contains("required", StringComparison.Ordinal));
        Assert.Contains(differences, d => d.Contains("SurveyMeta.tone", StringComparison.Ordinal) && d.Contains("narrowing", StringComparison.Ordinal) && d.Contains("plain", StringComparison.Ordinal));
    }

    [Fact]
    public void A_required_step_leaves_out_only_the_null_change_on_the_same_field()
    {
        var released = Clone(Current);
        Field(released, "surveyForm", "tone")["nullable"] = true;
        var current = released.DeepClone().AsObject();
        Field(current, "surveyForm", "tone")["required"] = true;
        Field(current, "surveyForm", "tone")["nullable"] = false;
        current["enums"]!.AsArray().Single(e => (string?)e!["name"] == "SurveyTone")!["values"] = new JsonArray("friendly");
        var differences = Compare(released, current);
        Assert.Equal(2, differences.Count);
        Assert.Contains(differences, d => d.Contains("surveyForm.tone", StringComparison.Ordinal) && d.Contains("required", StringComparison.Ordinal));
        Assert.Contains(differences, d => d.Contains("surveyForm.tone", StringComparison.Ordinal) && d.Contains("narrowing", StringComparison.Ordinal) && d.Contains("plain", StringComparison.Ordinal));
        Assert.DoesNotContain(differences, d => d.Contains("no longer allows null", StringComparison.Ordinal));
    }
}
