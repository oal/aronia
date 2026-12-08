using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Problems;

namespace Aronia.Core.Tests;

public sealed class DraftsTests
{
    private static JsonObject Defaults => TestSchemas.Article.CreateDefaults();

    [Fact]
    public void A_patch_reports_only_the_fields_whose_values_change()
    {
        var snapshot = Defaults;
        snapshot["heading"] = "Hello";

        var outcome = Drafts.ApplyPatch(TestSchemas.Article, snapshot,
            new JsonObject { ["heading"] = "Hello", ["summary"] = "New", ["minutes"] = 5.0 }, null);

        Assert.Equal(["summary", "minutes"], outcome.Changes.Select(c => c.Path));
        Assert.Equal(5, outcome.Snapshot["minutes"]!.GetValue<int>());
        Assert.Equal("Hello", outcome.Snapshot["heading"]!.GetValue<string>());
    }

    [Fact]
    public void Unset_restores_the_default()
    {
        var snapshot = Defaults;
        snapshot["tagline"] = "Changed";
        snapshot["summary"] = "Something";

        var outcome = Drafts.ApplyPatch(TestSchemas.Article, snapshot, null, ["tagline", "summary"]);

        Assert.Equal("Hi", outcome.Snapshot["tagline"]!.GetValue<string>());
        Assert.Null(outcome.Snapshot["summary"]);
        Assert.Equal(2, outcome.Changes.Count);
    }

    [Fact]
    public void Unknown_fields_and_nested_paths_are_usage_errors()
    {
        var unknown = Assert.Throws<ProblemException>(() => Drafts.ApplyPatch(TestSchemas.Article, Defaults, new JsonObject { ["nope"] = 1 }, null));
        Assert.Equal("unknownField", unknown.Problem.Reason);
        var nested = Assert.Throws<ProblemException>(() => Drafts.ApplyPatch(TestSchemas.Article, Defaults, new JsonObject { ["seo.title"] = "x" }, null));
        Assert.Equal("unknownField", nested.Problem.Reason);
        var intoScalar = Assert.Throws<ProblemException>(() => Drafts.ApplyPatch(TestSchemas.Article, Defaults, new JsonObject { ["heading.title"] = "x" }, null));
        Assert.Equal("badPath", intoScalar.Problem.Reason);
        var malformed = Assert.Throws<ProblemException>(() => Drafts.ApplyPatch(TestSchemas.Article, Defaults, new JsonObject { ["heading[0]"] = "x" }, null));
        Assert.Equal("badPath", malformed.Problem.Reason);
    }

    [Fact]
    public void A_field_in_both_set_and_unset_is_a_usage_error()
    {
        var ex = Assert.Throws<ProblemException>(() => Drafts.ApplyPatch(TestSchemas.Article, Defaults, new JsonObject { ["summary"] = "x" }, ["summary"]));
        Assert.Equal(ProblemCode.Usage, ex.Problem.Code);
    }

    [Fact]
    public void Changed_fields_compare_against_the_base_in_schema_order()
    {
        var baseFields = Defaults;
        baseFields["heading"] = "Base";
        var draft = (JsonObject)baseFields.DeepClone();
        draft["minutes"] = 3;
        draft["heading"] = "Draft";

        Assert.Equal(["heading", "minutes"], Drafts.ChangedFields(TestSchemas.Article, draft, baseFields));
    }

    [Fact]
    public void A_draft_read_overlays_its_changed_fields_on_what_is_published_now()
    {
        var published = Defaults;
        published["heading"] = "Published later";
        published["summary"] = "Published summary";
        var draft = Defaults;
        draft["heading"] = "Stale";
        draft["summary"] = "Draft summary";

        var read = Drafts.Overlay(published, draft, ["summary"]);

        Assert.Equal("Published later", read["heading"]!.GetValue<string>());
        Assert.Equal("Draft summary", read["summary"]!.GetValue<string>());
    }
}
