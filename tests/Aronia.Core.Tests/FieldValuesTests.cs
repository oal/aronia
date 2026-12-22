using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Problems;

namespace Aronia.Core.Tests;

public sealed class FieldValuesTests
{
    [Theory]
    [InlineData("heading", "\"Hello\"", "\"Hello\"")]
    [InlineData("minutes", "5", "5")]
    [InlineData("minutes", "5.0", "5")]
    [InlineData("views", "9007199254740991", "9007199254740991")]
    [InlineData("rating", "4.5", "4.5")]
    [InlineData("rating", "4", "4")]
    [InlineData("featured", "true", "true")]
    [InlineData("publishedOn", "\"2027-03-01\"", "\"2027-03-01\"")]
    [InlineData("opensAt", "\"09:30\"", "\"09:30:00\"")]
    [InlineData("opensAt", "\"09:30:15.5\"", "\"09:30:15.5\"")]
    [InlineData("startsAt", "\"2027-03-01T10:30:00+01:00\"", "\"2027-03-01T09:30:00Z\"")]
    [InlineData("startsAt", "\"2027-03-01T09:30:00.123Z\"", "\"2027-03-01T09:30:00.123Z\"")]
    public void Normalize_returns_the_canonical_form(string field, string input, string expected)
    {
        var result = FieldValues.Normalize(TestSchemas.Field(field), JsonNode.Parse(input));
        Assert.Equal(expected, result!.ToJsonString());
    }

    [Theory]
    [InlineData("heading", "5")]
    [InlineData("minutes", "\"5\"")]
    [InlineData("minutes", "1.5")]
    [InlineData("minutes", "3000000000")]
    [InlineData("views", "9007199254740993")]
    [InlineData("featured", "\"yes\"")]
    [InlineData("publishedOn", "\"01.03.2027\"")]
    [InlineData("publishedOn", "\"2027-02-30\"")]
    [InlineData("opensAt", "\"25:00\"")]
    [InlineData("startsAt", "\"2027-03-01T09:30:00\"")]
    [InlineData("startsAt", "\"2027-03-01\"")]
    [InlineData("startsAt", "\"2027-03-01T10:30:00+01:00\\n\"")]
    [InlineData("body", "\"<p>hi</p>\"")]
    public void Normalize_rejects_values_of_the_wrong_kind(string field, string input)
    {
        var ex = Assert.Throws<ProblemException>(() => FieldValues.Normalize(TestSchemas.Field(field), JsonNode.Parse(input)));
        Assert.Equal(ProblemCode.Validation, ex.Problem.Code);
        Assert.Equal("fieldInvalid", ex.Problem.Reason);
        Assert.Equal("/fields/" + field, ex.Problem.Errors[0].Pointer);
    }

    [Fact]
    public void Null_is_accepted_for_required_and_nullable_fields_but_not_for_fields_with_a_default()
    {
        Assert.Null(FieldValues.Normalize(TestSchemas.Field("heading"), null));
        Assert.Null(FieldValues.Normalize(TestSchemas.Field("summary"), null));
        Assert.Throws<ProblemException>(() => FieldValues.Normalize(TestSchemas.Field("tagline"), null));
        Assert.Throws<ProblemException>(() => FieldValues.Normalize(TestSchemas.Field("minutes"), null));
    }

    [Fact]
    public void Check_reports_missing_required_fields_and_broken_constraints()
    {
        var fields = TestSchemas.Article.CreateDefaults();
        fields["heading"] = "A heading that is too long";
        fields["minutes"] = 61;
        fields["slug"] = "Not A Slug";

        var issues = FieldValues.Check(TestSchemas.Article, fields);

        Assert.Contains(issues, i => i is { Path: "/fields/publishedOn", Code: "requiredMissing" });
        Assert.Contains(issues, i => i is { Path: "/fields/heading", Code: "fieldInvalid" });
        Assert.Contains(issues, i => i is { Path: "/fields/minutes", Code: "fieldInvalid" });
        Assert.Contains(issues, i => i is { Path: "/fields/slug", Code: "fieldInvalid" });
        Assert.Equal(4, issues.Count);
    }

    [Fact]
    public void An_empty_string_is_missing_for_a_required_field()
    {
        var fields = TestSchemas.Article.CreateDefaults();
        fields["slug"] = "ok";
        fields["heading"] = "";
        fields["publishedOn"] = "2027-03-01";

        var issues = FieldValues.Check(TestSchemas.Article, fields);

        Assert.Equal("/fields/heading", Assert.Single(issues).Path);
    }
}
