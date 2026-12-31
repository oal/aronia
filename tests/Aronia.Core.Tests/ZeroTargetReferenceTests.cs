using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>
/// References with no target types in the model (docs/spec/04-schema.md#content-types-from-packages): the manifest
/// accepts an optional one, no value or expansion is allowed in it, and a required one is refused.
/// </summary>
public sealed class ZeroTargetReferenceTests
{
    private const string Related = """{ "key": "related", "kind": "ref", "nullable": true, "targets": [] }""";

    private static string ManifestWith(string related) => $$"""
        {
          "formatVersion": 1,
          "hash": "sha256:zero-targets",
          "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
          "types": [
            { "key": "article", "name": "Article", "kind": "entry", "localized": false, "titleField": "title",
              "fields": [
                { "key": "title", "kind": "text", "required": true },
                {{related}},
                { "key": "relatedList", "kind": "refs", "default": [], "targets": [] },
                { "key": "link", "kind": "link", "nullable": true }
              ] },
            { "key": "page", "name": "Page", "kind": "page", "localized": false, "titleField": "title",
              "route": { "tokens": ["parent", "slug"], "tree": true },
              "fields": [
                { "key": "slug", "kind": "slug", "required": true, "builtIn": true },
                { "key": "title", "kind": "text", "required": true }
              ] },
            { "key": "author", "name": "Author", "kind": "entry", "localized": false, "titleField": "name",
              "fields": [ { "key": "name", "kind": "text", "required": true } ] }
          ]
        }
        """;

    private static readonly ContentSchema Schema = ContentSchema.Parse(ManifestWith(Related));

    [Fact]
    public void An_optional_reference_with_no_targets_parses_with_an_empty_target_list()
    {
        var article = Schema.FindType("article")!;
        Assert.Empty(article.FindField("related")!.Targets);
        Assert.False(article.FindField("related")!.Required);
        Assert.Empty(article.FindField("relatedList")!.Targets);
    }

    [Theory]
    [InlineData("ref")]
    [InlineData("refs")]
    [InlineData("asset")]
    public void A_required_reference_with_no_targets_is_refused(string kind)
    {
        var manifest = ManifestWith($$"""{ "key": "related", "kind": "{{kind}}", "required": true, "nullable": false, "targets": [] }""");

        var error = Assert.Throws<InvalidManifestException>(() => ContentSchema.Parse(manifest));
        Assert.Equal("The required reference field 'article.related' has no targets.", error.Message);
    }

    [Fact]
    public void A_write_to_a_reference_with_no_targets_is_refused()
    {
        var article = Schema.FindType("article")!;
        var id = Guid.CreateVersion7();
        var normalizer = new ValueNormalizer(Schema);
        normalizer.Normalize(article.FindField("related")!, new JsonObject { ["id"] = id.ToString(), ["type"] = "article" }, "/fields/related");

        var pending = Assert.Single(normalizer.References);
        Assert.NotNull(pending.AllowedTypes);
        Assert.Empty(pending.AllowedTypes!);
        var heads = new Dictionary<Guid, EntryHead> { [id] = new(id, "article", null, "active") };
        var error = Assert.Throws<ProblemException>(() => ReferenceResolver.Check(pending, heads, Schema, null, null));
        Assert.Equal("fieldInvalid", error.Problem.Reason);
        Assert.Equal("/fields/related", error.Problem.Errors[0].Pointer);
        Assert.Equal($"'related' can't have a value, since the model has no type it can point to: remove '{id}', a 'article'", error.Problem.Errors[0].Message);
    }

    [Fact]
    public void An_invalid_reference_syntax_says_the_field_allows_no_target_types()
    {
        var article = Schema.FindType("article")!;
        var error = Assert.Throws<ProblemException>(() =>
            new ValueNormalizer(Schema).Normalize(article.FindField("related")!, JsonNode.Parse("\"not-a-reference\""), "/fields/related"));
        Assert.Equal("/fields/related", error.Problem.Errors[0].Pointer);
        Assert.Equal("It allows no target types.", error.Problem.Hint);
    }

    [Fact]
    public void Publish_checks_refuse_a_stored_reference_when_the_field_has_no_targets()
    {
        var article = Schema.FindType("article")!;
        var id = Guid.CreateVersion7();
        var values = article.CreateDefaults();
        values["title"] = "Title";
        values["related"] = new JsonObject { ["id"] = id.ToString(), ["type"] = "article" };

        var issue = Assert.Single(FieldValues.Check(article, values, Schema), i => i.Path == "/fields/related");
        Assert.Equal("fieldInvalid", issue.Code);
        Assert.Equal($"'related' can't have a value, since the model has no type it can point to: remove '{id}', a 'article'", issue.Message);
    }

    [Fact]
    public void A_reference_with_no_targets_cannot_be_expanded_while_an_empty_link_still_points_to_any_entry_type()
    {
        var article = Schema.FindType("article")!;

        var stub = SelectParser.Check(SelectParser.Parse("related"), Schema, article, []);
        Assert.Null(stub.Fields["related"].Expand);

        var refused = Assert.Throws<ProblemException>(() => SelectParser.Check(SelectParser.Parse("related{title}"), Schema, article, []));
        Assert.Equal("badSelect", refused.Problem.Reason);
        Assert.Contains("'related' has no target types, so nothing in it can be selected", refused.Problem.Detail, StringComparison.Ordinal);

        var linked = SelectParser.Check(SelectParser.Parse("link{...page{title}}"), Schema, article, []);
        Assert.Equal("page", Assert.Single(linked.Fields["link"].Expand!.Fragments).Key);
    }

    [Fact]
    public void Adding_or_removing_the_last_target_is_an_alterField_step()
    {
        var withAuthor = ContentSchema.Parse(ManifestWith(Related.Replace("[]", "[\"author\"]", StringComparison.Ordinal))
            .Replace("sha256:zero-targets", "sha256:with-author", StringComparison.Ordinal));

        var added = Assert.Single(SchemaPlanner.Plan(Schema, withAuthor).Steps);
        Assert.Equal(SchemaStepKind.AlterField, added.Kind);
        Assert.Contains("accept more types", added.Description, StringComparison.Ordinal);
        Assert.False(added.ConsumerSafe);

        var removed = Assert.Single(SchemaPlanner.Plan(withAuthor, Schema).Steps);
        Assert.Equal(SchemaStepKind.AlterField, removed.Kind);
        Assert.Contains("stop accepting author", removed.Description, StringComparison.Ordinal);
        Assert.Contains("published values that break", removed.Description, StringComparison.Ordinal);
    }
}
