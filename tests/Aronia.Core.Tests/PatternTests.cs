using System.Diagnostics;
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
    [InlineData("^[a-z]+$", "aaaa", null)]
    [InlineData("^[a-z]+$", "b1", "doesn't match the pattern ^[a-z]+$")]
    [InlineData("^(?=a)(a+)+$", "aaaa", null)]
    [InlineData("^(?=a)(a+)+$", null, "took too long to check against the pattern ^(?=a)(a+)+$; try again, or simplify the pattern if it keeps happening")]
    public void A_models_pattern_says_when_it_took_too_long(string pattern, string? text, string? problem)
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

    /// <summary>
    /// Whoever writes a draft chooses the text, so matching mustn't keep or build much of it: .NET's engine without
    /// backtracking makes gigabytes of this one, and holds them as long as the pattern.
    /// </summary>
    [Fact]
    public void A_text_cant_make_a_models_pattern_take_much_memory_or_time()
    {
        const string Pattern = @"(?:[ab].{0,300}\b.{0,300}){2}!$";
        var random = new Random(356);
        var text = string.Concat(Enumerable.Range(0, 1000).Select(_ => "ab "[random.Next(3)]));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        Assert.NotEqual(true, new PatternCheck().Matches(Pattern, text));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 32 * 1024 * 1024);
        Assert.InRange(Stopwatch.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void A_match_that_ran_out_of_time_is_tried_once_more_with_a_longer_limit()
    {
        var limits = new List<TimeSpan>();
        var patterns = new PatternCheck();
        bool? Match(int timeouts, bool matches)
        {
            limits.Clear();
            return patterns.Matches("a", limit =>
            {
                limits.Add(limit);
                return limits.Count <= timeouts ? throw new RegexMatchTimeoutException() : matches;
            });
        }

        // A second try that answers at once spends next to nothing of the allowance, so a busy machine may pause many.
        Assert.All(Enumerable.Range(0, 20), i =>
        {
            Assert.Equal(i % 2 == 0, Match(timeouts: 1, matches: i % 2 == 0));
            Assert.Equal([PatternCheck.First, PatternCheck.Retry], limits);
        });
        Assert.True(Match(timeouts: 0, matches: true));
        Assert.Equal([PatternCheck.First], limits);
        Assert.Null(Match(timeouts: 2, matches: true));
        Assert.Equal([PatternCheck.First, PatternCheck.Retry], limits);

        // The second tries' time is spent: many slow values cost the first limit each.
        Assert.Null(Match(timeouts: 1, matches: true));
        Assert.Equal([PatternCheck.First], limits);
        Assert.True(Match(timeouts: 0, matches: true));
    }

    /// <summary>A line break at the end is named when the pattern would match without it, and costs no more than one limit for a whole operation.</summary>
    [Theory]
    [InlineData("^[a-z]+$", "aaaa\n", "doesn't match the pattern ^[a-z]+$ (it ends with a line break)")]
    [InlineData("^[a-z]+$", "b1\n", "doesn't match the pattern ^[a-z]+$")]
    [InlineData("^[b]+", "a\n", "doesn't match the pattern ^[b]+")]
    [InlineData("^(?=a)(a+)+$", "aaaa\n", "doesn't match the pattern ^(?=a)(a+)+$ (it ends with a line break)")]
    public void A_final_line_break_is_named(string pattern, string text, string problem)
    {
        var schema = TestSchemas.With("sha256:pattern", ("""{ "maxLength": 10 }""", new JsonObject { ["pattern"] = pattern }.ToJsonString()));
        var issue = Assert.Single(FieldValues.CheckField(schema.FindType("article")!.FindField("heading")!, new JsonObject { ["heading"] = text }));
        Assert.Equal($"'heading' {problem}", issue.Message);
        var input = JsonDocument.Parse(new JsonObject { ["type"] = "string", ["pattern"] = pattern.Replace("(?=a)", "", StringComparison.Ordinal) }.ToJsonString()).RootElement;
        Assert.Equal("badInput", Assert.Single(InputBinding.Validate(input, text)).Code);
    }

    [Fact]
    public void Saying_more_in_a_refusal_has_one_limit_and_takes_nothing_from_the_second_tries()
    {
        var patterns = new PatternCheck();
        var limits = new List<TimeSpan>();
        bool Slow(TimeSpan limit)
        {
            limits.Add(limit);
            throw new RegexMatchTimeoutException();
        }
        Assert.True(patterns.Explains(_ => true));
        Assert.False(patterns.Explains(Slow));
        Assert.False(patterns.Explains(Slow));
        Assert.Equal([PatternCheck.First], limits);
        Assert.Null(patterns.Matches("a", Slow));
        Assert.Equal([PatternCheck.First, PatternCheck.First, PatternCheck.Retry], limits);
    }

    [Fact]
    public void Everything_checked_with_one_check_shares_a_patterns_second_tries()
    {
        var schema = TestSchemas.With("sha256:pattern", ("""{ "maxLength": 10 }""", """{ "pattern": "^(?=a)(a+)+$" }"""));
        var heading = new JsonObject { ["heading"] = Runaway };
        var patterns = new PatternCheck();
        var set = schema.FindType("article")!;
        Assert.Contains(FieldValues.Check(set, heading, schema, patterns), i => i.Message.Contains("took too long", StringComparison.Ordinal));
        var limits = new List<TimeSpan>();
        bool Slow(TimeSpan limit)
        {
            limits.Add(limit);
            throw new RegexMatchTimeoutException();
        }
        Assert.Null(patterns.Matches("^(?=a)(a+)+$", Slow));
        Assert.Equal([PatternCheck.First], limits);
        // Another pattern still has its own.
        limits.Clear();
        Assert.Null(patterns.Matches("^b+$", Slow));
        Assert.Equal([PatternCheck.First, PatternCheck.Retry], limits);
        // Computing a draft's values asks only what is missing.
        Assert.DoesNotContain(FieldValues.Check(set, heading, schema, patterns: null), i => i.Path == "/fields/heading");
    }

    [Fact]
    public void A_text_over_its_length_isnt_matched()
    {
        var schema = TestSchemas.With("sha256:pattern", ("""{ "maxLength": 10 }""", """{ "maxLength": 10, "pattern": "^(?=a)(a+)+$" }"""));
        var issue = Assert.Single(FieldValues.CheckField(schema.FindType("article")!.FindField("heading")!, new JsonObject { ["heading"] = Runaway }));
        Assert.Equal("'heading' is 61 characters; the maximum is 10", issue.Message);
    }
}
