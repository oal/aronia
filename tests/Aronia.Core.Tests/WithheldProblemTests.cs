using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Operations.Runs;
using Aronia.Plans;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Sync;

namespace Aronia.Core.Tests;

/// <summary>What an actor that withholds personal data gets of a problem and a warning about such a field (docs/spec/08-agents.md#personal-data).</summary>
public sealed class WithheldProblemTests
{
    /// <summary>The test manifest with personal data in an article's <c>minutes</c> and <c>summary</c>.</summary>
    private static readonly ContentSchema Schema = TestSchemas.With("sha256:personal",
        ("\"key\": \"minutes\",", "\"key\": \"minutes\", \"personalData\": true,"),
        ("\"key\": \"summary\",", "\"key\": \"summary\", \"personalData\": true, \"renamedFrom\": [\"about\"],"));

    private static readonly Actor Reader = Actor.LocalDeveloper("test");

    private static readonly Actor Withholding = Reader with { WithholdsPersonalData = true };

    private const string Minimum = "'minutes' is -4321.5; the minimum is 0";

    private const string Duplicate = "'summary' is \"Kari Nordmann\" in 'en', like entry '0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90'";

    private const string Heading = "'heading' is 12 characters; the maximum is 10";

    private static Problem Refused(string? type, string? detail = null) => new()
    {
        Code = ProblemCode.Validation,
        Reason = "fieldInvalid",
        Title = "The entry can't be published",
        Detail = detail ?? $"{Minimum}. {Duplicate}. {Heading}.",
        Errors = [new("/fields/minutes", "fieldInvalid", Minimum), new("/fields/summary", "notUnique", Duplicate), new("/fields/heading", "fieldInvalid", Heading)],
        EntryType = type,
    };

    private static string Json(Problem problem) => JsonSerializer.Serialize(problem, AroniaJson.Context.Problem);

    [Theory]
    [InlineData("article", null)]
    [InlineData(null, null)]
    [InlineData("article", "Three fields break a rule: -4321.5 and Kari Nordmann among them.")]
    public void A_message_that_names_a_personal_value_says_it_is_withheld(string? type, string? detail)
    {
        var shown = EntryLoader.Withhold(Withholding, Schema, Refused(type, detail));

        Assert.DoesNotContain("-4321.5", Json(shown), StringComparison.Ordinal);
        Assert.DoesNotContain("Nordmann", Json(shown), StringComparison.Ordinal);
        Assert.Equal(["/fields/minutes", "/fields/summary", "/fields/heading"], shown.Errors.Select(e => e.Pointer));
        Assert.All(shown.Errors.Take(2), e => Assert.Contains("withheld", e.Message, StringComparison.Ordinal));
        Assert.Contains(shown.Errors[0].Message, shown.Detail, StringComparison.Ordinal);
        Assert.Contains(Heading, shown.Detail, StringComparison.Ordinal);
        Assert.Equal(Json(shown), Json(EntryLoader.Withhold(Withholding, Schema, shown)));
        Assert.Equal(Json(Refused(type, detail)), Json(EntryLoader.Withhold(Reader, Schema, Refused(type, detail))));
    }

    [Fact]
    public void A_message_about_what_a_personal_field_accepts_stays()
    {
        var problem = Refused("article") with
        {
            Detail = "'summary' must be a string.",
            Errors = [new("/fields/summary", "fieldInvalid", "'summary' must be a string"), new("/fields/summary", "requiredMissing", "'summary' is required to publish")],
        };
        Assert.Equal(Json(problem), Json(EntryLoader.Withhold(Withholding, Schema, problem)));
    }

    [Fact]
    public void A_problem_that_tells_of_another_withholds_the_message_it_repeats()
    {
        var cause = Refused("article");
        var shown = EntryLoader.Withhold(Withholding, Schema, cause with
        {
            Detail = "The changeset would fail when it comes due: " + cause.Detail,
            Errors = [new("/scheduled/1", "fieldInvalid", cause.Detail!), .. cause.Errors],
            EntryType = null,
        });

        Assert.StartsWith("The changeset would fail when it comes due: 'minutes' ", shown.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("-4321.5", Json(shown), StringComparison.Ordinal);
        Assert.DoesNotContain("Nordmann", Json(shown), StringComparison.Ordinal);
    }

    /// <summary>A computed value's exception may quote any field of the entry, and the problem repeats it in its detail alone.</summary>
    [Theory]
    [InlineData("article")]
    [InlineData(null)]
    public void What_an_exception_said_of_a_computed_value_is_withheld_wherever_it_is_repeated(string? type)
    {
        var schema = TestSchemas.With("sha256:computed",
            ("\"key\": \"summary\",", "\"key\": \"summary\", \"personalData\": true,"),
            ("\"tree\": true },", "\"tree\": true }, \"computed\": [ { \"key\": \"initials\", \"kind\": \"text\", \"nullable\": false } ],"));
        var problem = new Problem
        {
            Code = ProblemCode.Validation, Reason = "fieldInvalid", Title = "A computed field couldn't be computed",
            Detail = "'article' couldn't compute 'initials': No initials in 'Kari Nordmann'",
            Errors = [new("/fields/initials", "fieldInvalid", "Couldn't be computed")],
            EntryType = type,
        };
        var scheduled = problem with
        {
            Reason = "breaksScheduled",
            Detail = "The changeset would fail when it comes due: " + problem.Detail,
            Errors = [new("/scheduled/1", "fieldInvalid", problem.Detail), .. problem.Errors],
            EntryType = null,
        };

        foreach (var told in new[] { problem, scheduled })
        {
            var shown = EntryLoader.Withhold(Withholding, schema, told);
            Assert.DoesNotContain("Nordmann", Json(shown), StringComparison.Ordinal);
            Assert.Equal(EntryLoader.WithheldText, shown.Detail);
            Assert.Equal("/fields/initials", shown.Errors[^1].Pointer);
            Assert.Equal("Couldn't be computed", shown.Errors[^1].Message);
            Assert.Equal(Json(shown), Json(EntryLoader.Withhold(Withholding, schema, shown)));
            Assert.Equal(Json(told), Json(EntryLoader.Withhold(Reader, schema, told)));
        }
        // Kept on a changeset from before the model lost or renamed the computed field.
        var kept = problem with { Errors = [new("/fields/monogram", "fieldInvalid", "Couldn't be computed")], EntryType = null };
        Assert.Equal(EntryLoader.WithheldText, EntryLoader.Withhold(Withholding, schema, kept).Detail);
        // A model without personal data has none to quote.
        var plain = TestSchemas.With("sha256:plain", ("\"tree\": true },", "\"tree\": true }, \"computed\": [ { \"key\": \"initials\", \"kind\": \"text\", \"nullable\": false } ],"));
        Assert.Equal(Json(problem), Json(EntryLoader.Withhold(Withholding, plain, problem)));
    }

    [Fact]
    public void What_a_sync_source_answered_is_withheld()
    {
        var problem = Fail.Unavailable(UnavailableReason.SyncSourceUnavailable, "The sync source 'prod' answered 500 to sync.changes: Kari Nordmann", "Check its URL.").Problem;
        var shown = EntryLoader.Withhold(Withholding, Schema, problem);

        Assert.Equal((EntryLoader.WithheldText, problem.Hint, problem.Reason), (shown.Detail, shown.Hint, shown.Reason));
        Assert.Equal(Json(shown), Json(EntryLoader.Withhold(Withholding, Schema, shown)));
        Assert.Equal(Json(problem), Json(EntryLoader.Withhold(Reader, Schema, problem)));
    }

    [Theory]
    [InlineData("summary")]
    [InlineData("about")]
    public void A_conflict_names_the_field_without_either_value(string key)
    {
        var problem = Refused("article") with
        {
            Detail = "Changed.",
            Errors = [new("/set/" + key, "fieldConflict", "Changed on both sides")],
            Extensions = new JsonObject
            {
                ["fields"] = new JsonArray(
                    new JsonObject { ["field"] = key, ["current"] = "Kari Nordmann", ["yours"] = "Ola Nordmann" },
                    new JsonObject { ["field"] = "heading", ["current"] = "One", ["yours"] = "Two" }),
            },
        };
        var fields = EntryLoader.Withhold(Withholding, Schema, problem).Extensions!["fields"]!.AsArray();

        Assert.Equal($$"""{"field":"{{key}}","current":null,"yours":null,"withheld":true}""", fields[0]!.ToJsonString());
        Assert.Equal("""{"field":"heading","current":"One","yours":"Two"}""", fields[1]!.ToJsonString());
        Assert.Equal("Kari Nordmann", (string?)problem.Extensions["fields"]![0]!["current"]);
    }

    [Fact]
    public void A_runs_problem_and_its_results_warnings_are_withheld_alike()
    {
        var run = new RunView(Guid.NewGuid(), "plans.apply", "failed", new RunProgress(1, 2),
            new JsonObject { ["warnings"] = new JsonArray(new JsonObject { ["code"] = "fieldInvalid", ["path"] = "/fields/minutes", ["message"] = Minimum }) },
            (JsonObject)JsonSerializer.SerializeToNode(Refused(null), AroniaJson.Context.Problem)!, false, default, default, null);
        var plan = new PlanApplyResult(null, [], false, false) { Run = run, Warnings = [new WriteWarning("fieldInvalid", "/fields/minutes", Minimum)] };

        var shown = Assert.IsType<PlanApplyResult>(EntryLoader.Withhold(Withholding, Schema, (object)plan));
        var text = JsonSerializer.Serialize(shown, AroniaJson.Context.PlanApplyResult);
        Assert.DoesNotContain("-4321.5", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Nordmann", text, StringComparison.Ordinal);
        Assert.Contains("withheld", shown.Warnings[0].Message, StringComparison.Ordinal);
        Assert.Equal("fieldInvalid", (string?)shown.Run!.Problem!["reason"]);
    }

    [Fact]
    public void A_value_under_an_earlier_key_is_withheld_under_the_fields_name()
    {
        var fields = new JsonObject { ["about"] = "Kari Nordmann", ["heading"] = "One", ["minutes"] = null };

        Assert.Equal(["summary"], EntryLoader.Withhold(Withholding, Schema.FindType("article")!, fields));
        Assert.Equal("""{"heading":"One","minutes":null}""", fields.ToJsonString());
    }

    [Fact]
    public void A_publish_checks_localized_title_is_withheld_with_its_message()
    {
        var problem = new Problem
        {
            Code = ProblemCode.Validation,
            Reason = "checkFailed",
            Title = "The entry can't be published",
            Detail = Minimum,
            Errors = [new("/fields/minutes", "checkFailed", Minimum)
            {
                Title = new LocalizedText(Minimum, "Bioen: Kari Nordmann"),
                Detail = "Detail: Kari Nordmann",
                Hint = "Hint: Kari Nordmann",
            }],
            EntryType = "article",
        };

        var shown = EntryLoader.Withhold(Withholding, Schema, problem);
        Assert.DoesNotContain("Nordmann", Json(shown), StringComparison.Ordinal);
        Assert.Equal("/entry", shown.Errors[0].Pointer);
        Assert.Equal(EntryLoader.WithheldText, shown.Errors[0].Message);
        Assert.Equal(new LocalizedText(EntryLoader.WithheldText), shown.Errors[0].Title);
        Assert.Null(shown.Errors[0].Detail);
        Assert.Null(shown.Errors[0].Hint);
        Assert.Null(shown.Detail);
        Assert.Null(shown.Hint);

        var kept = EntryLoader.Withhold(Reader, Schema, problem);
        Assert.Equal("Bioen: Kari Nordmann", kept.Errors[0].Title?.Nb);
        Assert.Equal(("Detail: Kari Nordmann", "Hint: Kari Nordmann"), (kept.Errors[0].Detail, kept.Errors[0].Hint));
        Assert.Contains("\"title\":{\"en\":\"'minutes' is -4321.5; the minimum is 0\",\"nb\":\"Bioen: Kari Nordmann\"}", Json(kept));
    }

    [Fact]
    public void An_error_whose_field_is_withheld_loses_its_detail_and_hint_too()
    {
        var problem = new Problem
        {
            Code = ProblemCode.Validation,
            Reason = "fieldInvalid",
            Title = "The entry can't be published",
            Detail = "Field problem: Kari Nordmann",
            Errors = [new("/fields/summary", "fieldInvalid", "Field problem: Kari Nordmann") { Detail = "Kari Nordmann", Hint = "Fix Kari Nordmann" }],
            EntryType = "article",
        };

        var shown = EntryLoader.Withhold(Withholding, Schema, problem);
        Assert.DoesNotContain("Nordmann", Json(shown), StringComparison.Ordinal);
        Assert.Null(shown.Errors[0].Detail);
        Assert.Null(shown.Errors[0].Hint);
        Assert.Equal("Fix Kari Nordmann", problem.Errors[0].Hint);
    }

    [Fact]
    public void A_publish_checks_text_is_withheld_from_an_actor_without_content_read_with_the_content_read_sentence()
    {
        const string sentence = "Withheld: the text may name an entry's values, and reading them needs 'content.read'.";
        var writing = Reader with { Permissions = ["content.write"] };
        Assert.False(writing.ReadsContent);
        var problem = new Problem
        {
            Code = ProblemCode.Validation,
            Reason = "checkFailed",
            Title = "The entry can't be published",
            Detail = "Check text",
            Hint = "Check hint",
            Errors = [new("/fields/summary", "checkFailed", "Check text") { Title = new LocalizedText("Check text"), Detail = "Check detail", Hint = "Check hint" }],
            EntryType = "article",
        };

        var shown = EntryLoader.Withhold(writing, Schema, problem);
        Assert.Null(shown.Detail);
        Assert.Null(shown.Hint);
        Assert.Equal(sentence, shown.Errors[0].Message);
        Assert.Equal(sentence, shown.Errors[0].Title?.En);
        Assert.Equal(sentence, shown.Errors[0].Title?.Nb);
        Assert.Null(shown.Errors[0].Detail);
        Assert.Null(shown.Errors[0].Hint);
        Assert.DoesNotContain("may name personal data", Json(shown), StringComparison.Ordinal);
    }

    [Fact]
    public void A_personal_title_is_withheld_in_plan_and_sync_results()
    {
        var schema = TestSchemas.With("sha256:personal-title", ("\"key\": \"heading\",", "\"key\": \"heading\", \"personalData\": true,"));
        var step = new PlanStepResult(0, "set", Guid.NewGuid(), "updated") { Type = "article", Key = "news", Title = "Kari Nordmann" };
        var plan = new PlanApplyResult(Guid.NewGuid(), [step], false, false);

        var shown = Assert.IsType<PlanApplyResult>(EntryLoader.Withhold(Withholding, schema, (object)plan));
        var withheld = Assert.Single(shown.Steps);
        Assert.Equal((step.Entry, "article", "news", (string?)null), (withheld.Entry, withheld.Type, withheld.Key, withheld.Title));
        var writing = Reader with { Permissions = ["content.write"] };
        var unread = Assert.Single(Assert.IsType<PlanApplyResult>(EntryLoader.Withhold(writing, schema, (object)plan)).Steps);
        Assert.Equal(("article", "news", (string?)null), (unread.Type, unread.Key, unread.Title));

        var sync = new SyncResult("prod", "pulled", Guid.NewGuid(), [step], [], false);
        var withheldSync = Assert.Single(Assert.IsType<SyncResult>(EntryLoader.Withhold(Withholding, schema, (object)sync)).Applied);
        Assert.Equal((step.Entry, "article", "news", (string?)null), (withheldSync.Entry, withheldSync.Type, withheldSync.Key, withheldSync.Title));

        // A reader who gets the title keeps it.
        Assert.Equal("Kari Nordmann", Assert.Single(Assert.IsType<PlanApplyResult>(EntryLoader.Withhold(Reader, schema, (object)plan)).Steps).Title);
    }

    [Fact]
    public void A_stored_end_time_failure_is_withheld_on_a_type_without_personal_data_when_it_tells_of_a_check()
    {
        const string leak = "kari@example.org";
        var schema = TestSchemas.With("sha256:two-types",
            ("\"key\": \"minutes\",", "\"key\": \"minutes\", \"personalData\": true,"),
            ("\"types\": [", "\"types\": [ { \"key\": \"note\", \"name\": \"Note\", \"kind\": \"entry\", \"localized\": true, \"titleField\": \"heading\", \"fields\": [ { \"key\": \"heading\", \"kind\": \"text\", \"format\": null, \"required\": true, \"nullable\": false, \"localized\": true, \"default\": null, \"constraints\": {}, \"builtIn\": false } ] },"));
        var stored = new Problem
        {
            Code = ProblemCode.Validation,
            Reason = "breaksScheduled",
            Title = "The change would break a scheduled changeset",
            Detail = $"The changeset would fail when it comes due: Bad email {leak}",
            Errors = [new("/scheduled/1", "checkFailed", $"Bad email {leak}")
            {
                Title = new LocalizedText($"Bad email {leak}"),
                Detail = $"Detail: {leak}",
                Hint = $"Hint: {leak}",
            }],
            Extensions = new JsonObject { ["cause"] = new JsonObject { ["code"] = "validation", ["reason"] = "checkFailed" } },
        };
        var view = new EntryView
        {
            Id = Guid.NewGuid(),
            Type = "note",
            Locale = "en",
            Sys = new EntrySys
            {
                Site = "main",
                Version = null,
                Revision = 1,
                Status = EntryStatus.Unpublished,
                Title = "Note",
                Url = null,
                CreatedAt = default,
                UpdatedAt = default,
                PublishedAt = null,
                FirstPublishedAt = null,
                Parent = null,
                PublishUntilFailed = (JsonObject)JsonSerializer.SerializeToNode(stored, AroniaJson.Context.Problem)!,
            },
            Fields = new JsonObject { ["heading"] = "Note" },
        };
        Assert.False(schema.FindType("note")!.HoldsPersonalData);

        var shown = Assert.IsType<EntryView>(EntryLoader.Withhold(Withholding, schema, (object)view));
        var failure = shown.Sys.PublishUntilFailed!;
        Assert.DoesNotContain(leak, failure.ToJsonString(), StringComparison.Ordinal);
        Assert.Null(failure["detail"]);
        Assert.Null(failure["hint"]);
        var error = Assert.Single(failure["errors"]!.AsArray().OfType<JsonObject>());
        Assert.Equal(EntryLoader.WithheldText, (string?)error["message"]);
        Assert.Null(error["detail"]);
        Assert.Null(error["hint"]);
    }
}
