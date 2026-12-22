using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Content;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Problems;

namespace Aronia.Core.Tests;

/// <summary>Patterns checked while a request waits: a slow machine makes neither a refusal nor an exception of a valid value.</summary>
public sealed class PatternTests
{
    /// <summary>Text no backtracking matcher gets through with <c>(a+)+</c>.</summary>
    private static readonly string Runaway = new string('a', 60) + "!";

    [Fact]
    public void A_schemas_pattern_has_no_limit_on_the_clock_and_is_built_once()
    {
        var schema = JsonDocument.Parse("""{ "type": "string", "pattern": "^(a+)+$" }""").RootElement;
        Assert.Empty(InputBinding.Validate(schema, new string('a', 60)));
        Assert.Equal("badInput", Assert.Single(InputBinding.Validate(schema, Runaway)).Code);
        var pattern = InputBinding.PatternOf("^(a+)+$");
        Assert.Equal(Regex.InfiniteMatchTimeout, pattern.MatchTimeout);
        Assert.Same(pattern, InputBinding.PatternOf("^(a+)+$"));
    }

    [Theory]
    [InlineData("^(a+)+$", "aaaa", null)]
    [InlineData("^(a+)+$", null, "doesn't match the pattern ^(a+)+$")]
    // A lookahead needs backtracking.
    [InlineData("^(?=a)(a+)+$", "aaaa", null)]
    [InlineData("^(?=a)(a+)+$", "b", "doesn't match the pattern ^(?=a)(a+)+$")]
    [InlineData("^(?=a)(a+)+$", null, "took too long to check against the pattern ^(?=a)(a+)+$; try again, or simplify the pattern if it keeps happening")]
    public void A_models_pattern_backtracks_only_when_it_must_and_says_when_it_took_too_long(string pattern, string? text, string? problem)
    {
        var schema = TestSchemas.With("sha256:pattern", ("""{ "maxLength": 10 }""", new JsonObject { ["pattern"] = pattern }.ToJsonString()),
            ("\"key\": \"heading\",", "\"key\": \"heading\", \"personalData\": true,"));
        var issues = FieldValues.CheckField(schema.FindType("article")!.FindField("heading")!, new JsonObject { ["heading"] = text ?? Runaway });
        if (problem is null)
        {
            Assert.Empty(issues);
            return;
        }
        var issue = Assert.Single(issues);
        Assert.Equal(("/fields/heading", "fieldInvalid", $"'heading' {problem}"), (issue.Path, issue.Code, issue.Message));

        // It names the rule, never the value, so an actor that withholds personal data reads it too.
        var refused = new Problem
        {
            Code = ProblemCode.Validation, Reason = "fieldInvalid", Title = "The entry can't be published", Detail = issue.Message + ".",
            Errors = [new(issue.Path, issue.Code, issue.Message)], EntryType = "article",
        };
        var shown = EntryLoader.Withhold(Actor.LocalDeveloper("test") with { WithholdsPersonalData = true }, schema, refused);
        Assert.Equal(JsonSerializer.Serialize(refused, AroniaJson.Context.Problem), JsonSerializer.Serialize(shown, AroniaJson.Context.Problem));
    }
}
