using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>[Format] on text fields and the editor metadata in a manifest (M11-A, docs/spec/04-schema.md#editor-and-query-metadata).</summary>
public sealed class TextFormatTests
{
    private const string Summary = """{ "key": "summary", "kind": "text", "format": null,""";

    private const string Tagline = """{ "key": "tagline", "kind": "text", "format": null, "required": false, "nullable": false, "localized": false, "default": "Hi", "constraints": {}, "builtIn": false },""";

    [Theory]
    [InlineData("email", "kari@example.com", true)]
    [InlineData("email", "kari.nordmann+news@mail.example.org", true)]
    [InlineData("email", "kari@example", false)]
    [InlineData("email", "kari@@example.com", false)]
    [InlineData("email", "@example.com", false)]
    [InlineData("email", "kari @example.com", false)]
    [InlineData("email", "kari@example.com.", false)]
    [InlineData("url", "https://example.com/page?x=1", true)]
    [InlineData("url", "http://docs.example.org", true)]
    [InlineData("url", "/relative/page", false)]
    [InlineData("url", "mailto:kari@example.com", false)]
    [InlineData("url", "javascript:alert(1)", false)]
    [InlineData("url", "https://exa mple.com", false)]
    [InlineData("color", "#1a7f5a", true)]
    [InlineData("color", "#FFF", true)]
    [InlineData("color", "1a7f5a", false)]
    [InlineData("color", "#1a7f5", false)]
    [InlineData("color", "#ggg", false)]
    public void Formats_accept_what_they_name(string format, string value, bool ok) =>
        Assert.Equal(ok, FieldValues.FormatProblem(format, value) is null);

    [Fact]
    public void A_value_without_its_format_is_a_check_problem_and_a_list_checks_each_item()
    {
        var schema = TestSchemas.With("sha256:formats",
            (Summary, """{ "key": "summary", "kind": "text", "format": "email","""),
            (Tagline, Tagline + """ { "key": "links", "kind": "list", "format": null, "required": false, "nullable": false, "localized": false, "default": [], "constraints": {}, "builtIn": false, "item": { "kind": "text", "format": "url" } },"""));
        var article = schema.FindType("article")!;
        Assert.Equal("email", article.FindField("summary")!.TextFormat);
        var fields = new JsonObject { ["heading"] = "Hi", ["publishedOn"] = "2027-03-01", ["summary"] = "not an address", ["links"] = new JsonArray("https://example.com", "nope") };
        var issues = FieldValues.Check(article, fields, schema);
        Assert.Contains(issues, i => i.Path == "/fields/summary" && i.Code == "fieldInvalid" && i.Message.Contains("email", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Path == "/fields/links/1" && i.Code == "fieldInvalid");
        Assert.DoesNotContain(issues, i => i.Path == "/fields/links/0");
    }

    [Fact]
    public void An_unknown_text_format_is_an_invalid_manifest() =>
        Assert.Throws<InvalidManifestException>(() => TestSchemas.With("sha256:bad", (Summary, """{ "key": "summary", "kind": "text", "format": "phone",""")));

    [Fact]
    public void Labels_and_hints_plan_no_step_and_a_new_format_is_a_checked_change()
    {
        var labelled = TestSchemas.With("sha256:labelled",
            ("\"titleField\": \"heading\",", "\"titleField\": \"heading\", \"label\": \"Article\", \"description\": \"A story.\", \"writeMode\": true,"),
            (Summary, """{ "label": "Summary", "description": "Short.", "placeholder": "Say it briefly", "group": "Teaser", "order": 2, "hidden": true, "readOnly": true, "multiLine": true, "editor": "opening-hours/week", "key": "summary", "kind": "text", "format": null,"""),
            ("\"types\": [", "\"labels\": { \"nb\": { \"article\": \"Artikkel\", \"article.summary:placeholder\": \"Si det kort\" } }, \"types\": ["));
        Assert.Empty(SchemaPlanner.Plan(TestSchemas.Schema, labelled).Steps);

        var formatted = TestSchemas.With("sha256:formatted", (Summary, """{ "key": "summary", "kind": "text", "format": "url","""));
        var step = Assert.Single(SchemaPlanner.Plan(TestSchemas.Schema, formatted).Steps);
        Assert.Equal(SchemaStepKind.AlterField, step.Kind);
        Assert.Equal(SchemaCheck.Values, step.Check);
        Assert.Contains("check its format (url)", step.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void An_editor_key_reads_back_and_an_older_manifest_without_it_is_null()
    {
        // An older manifest without the member reads as none.
        Assert.Null(TestSchemas.Schema.FindType("article")!.FindField("summary")!.Editor);
        var withEditor = TestSchemas.With("sha256:editor",
            (Summary, """{ "editor": "opening-hours/week", "key": "summary", "kind": "text", "format": null,"""));
        var field = withEditor.FindType("article")!.FindField("summary")!;
        Assert.Equal("opening-hours/week", field.Editor);
        Assert.Equal("opening-hours/week", field.Manifest.Editor);

        var json = JsonSerializer.Serialize(withEditor.Manifest, AroniaJson.Context.ManifestDocument);
        var document = JsonSerializer.Deserialize(json, AroniaJson.Context.ManifestDocument)!;
        Assert.Equal("opening-hours/week", document.Types.Single(t => t.Key == "article").Fields.Single(f => f.Key == "summary").Editor);
    }
}
