using System.Collections;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Events;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Comments;
using Aronia.Operations.Entries;
using Aronia.Operations.Runs;
using Aronia.Plans;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Statistics;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>
/// What an actor that withholds personal data gets from every operation (docs/spec/08-agents.md#personal-data): results,
/// problems and replays name the field without its values. A result type that carries field values is listed here and has
/// its case in <see cref="EntryLoader"/>'s <c>Withhold</c>.
/// </summary>
public sealed class WithheldResultTests
{
    /// <summary>In every value of the field under test, and in nothing else.</summary>
    private const string Mark = "nordmann.example";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Actor Person = Actor.LocalDeveloper("test");

    private static readonly Actor Withholding = Person with { WithholdsPersonalData = true };

    /// <summary>Everything but reading content: no value at all is its to see (docs/spec/09-security.md#authorization).</summary>
    private static readonly Actor Writing = Person with { Permissions = [.. Operations.Access.Permissions.BuiltIn.Where(p => p != Operations.Access.Permissions.ContentRead)] };

    private static Task<AroniaTestHost> StartAsync() => AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddStatistics().WithSmallestBudget());

    /// <summary>An author whose email changed both in a changeset and in published content.</summary>
    private static async Task<(Guid Author, Guid Changeset)> ConflictAsync(AroniaTestHost host)
    {
        var author = (await host.ExecuteAsync(new CreateEntry
        {
            Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Kari", ["email"] = $"first@{Mark}" },
        })).Entry.Id;
        await host.PublishAsync(author);
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = "New address" })).Id;
        await host.ExecuteAsync(new UpdateEntry { Entry = new EntryRef(author), Set = new JsonObject { ["email"] = $"mine@{Mark}" }, Changeset = changeset });
        await host.ExecuteAsync(new UpdateEntry { Entry = new EntryRef(author), Set = new JsonObject { ["email"] = $"theirs@{Mark}" }, Target = "shared" });
        await host.PublishAsync(author);
        return (author, changeset);
    }

    private static string Text(AroniaTestHost host, OperationDescriptor operation, object? result) =>
        JsonSerializer.Serialize(result, host.Services.GetRequiredService<OperationCatalog>().ResultInfo(operation));

    private static string Text(Problem problem) => JsonSerializer.Serialize(problem, Json.AroniaJsonContext.Default.Problem);

    [Fact]
    public async Task No_operation_answers_with_a_withheld_value_in_its_result_or_its_problem()
    {
        await using var host = await StartAsync();
        var (author, changeset) = await ConflictAsync(host);
        var version = (await host.ExecuteAsync(new ListVersions { Entry = new EntryRef(author), Kind = "published" })).Items.First(v => v.Locale is null).Id;
        var revision = (await host.ExecuteAsync(new GetEntry { Entry = new EntryRef(author), Changeset = changeset })).Sys.Revision;

        // Each operation's first example, about this entry, this changeset and this version; a write as a dry run.
        async Task<string?> AnswerAsync(OperationDescriptor operation, Actor actor, bool inChangeset)
        {
            var input = JsonNode.Parse(operation.Metadata.Examples[0].Input)!.AsObject();
            foreach (var (key, value) in new[] { ("entry", author), ("changeset", changeset), ("version", version) })
            {
                if (operation.InputType.GetProperty(key, BindingFlags.IgnoreCase | BindingFlags.Public | BindingFlags.Instance) is not null)
                {
                    input[key] = key == "changeset" && !inChangeset ? null : value.ToString();
                }
            }
            if (operation.Name == "entries.update")
            {
                input["set"] = new JsonObject { ["email"] = "other@example.org" };
                input["baseRevision"] = 1;
                input.Remove("unset");
                input.Remove("ops");
            }
            else if (operation.Name == "entries.replacePart")
            {
                (input["locale"], input["fields"], input["baseRevision"]) = ("invariant", new JsonObject { ["name"] = "Kari N" }, revision);
            }
            else if (operation.Name == "changesets.publish")
            {
                input.Remove("contentHash");
                input.Remove("version");
            }
            else if (operation.Name == "entries.diff")
            {
                (input["from"], input["to"]) = ("published", "draft");
            }
            else if (operation.Name == "entries.getMany")
            {
                input["entries"] = new JsonArray(author.ToString());
            }
            foreach (var absent in input.Where(p => p.Value is null).Select(p => p.Key).ToList())
            {
                input.Remove(absent);
            }
            try
            {
                var result = await host.Executor.RunAsync(operation, host.Executor.BindInput(operation, input), new ExecutionOptions(actor, DryRun: operation.Metadata.Effect != Effect.Read), Ct);
                return Text(host, operation, result.Result);
            }
            catch (ProblemException ex)
            {
                return Text(ex.Problem);
            }
        }

        await using var held = await OneOperationsConnection.HoldAsync(host);
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in host.Services.GetRequiredService<OperationCatalog>().Operations.Where(o => o.Metadata.Examples.Count > 0))
        {
            foreach (var inChangeset in new[] { true, false })
            {
                var answer = await AnswerAsync(operation, Withholding, inChangeset);
                Assert.False(answer?.Contains(Mark, StringComparison.Ordinal) == true, $"{operation.Name}: {answer}");
                var unread = await AnswerAsync(operation, Writing, inChangeset);
                Assert.False(unread?.Contains(Mark, StringComparison.Ordinal) == true || unread?.Contains("\"Kari\"", StringComparison.Ordinal) == true, $"{operation.Name}: {unread}");
                if ((await AnswerAsync(operation, Person, inChangeset))?.Contains(Mark, StringComparison.Ordinal) == true)
                {
                    shown.Add(operation.Name);
                    // Said to be withheld (sync.changes scrubs, and says that).
                    Assert.Matches("withheld|\"scrubbed\":true", answer);
                }
            }
        }
        // These show it to a person, so the check above says something about them.
        string[] expected =
        [
            "entries.get", "entries.getMany", "entries.update", "entries.replacePart", "entries.diff", "entries.getVersion",
            "changesets.get", "changesets.diff", "changesets.validate", "changesets.publish",
        ];
        Assert.True(expected.All(shown.Contains), $"Shown by: {string.Join(", ", shown)}");
    }

    [Fact]
    public async Task A_conflict_is_told_without_its_values_wherever_the_changeset_is_read_checked_or_published()
    {
        await using var host = await StartAsync();
        var (author, changeset) = await ConflictAsync(host);
        var options = new ExecutionOptions(Withholding);

        var read = await host.Executor.ExecuteAsync(new GetChangeset { Changeset = changeset }, options, Ct);
        var marker = Assert.Single(Assert.Single(Assert.Single(read.Entries).Parts).Conflicts)!;
        Assert.Equal("email", (string?)marker["field"]);
        Assert.True((bool)marker["withheld"]!);

        var diff = await host.Executor.ExecuteAsync(new DiffChangeset { Changeset = changeset }, options, Ct);
        var change = Assert.Single(Assert.Single(Assert.Single(diff.Entries).Parts).Changes);
        Assert.Equal(("email", true), (change.Path, change.Withheld));

        var validation = await host.Executor.ExecuteAsync(new ValidateChangeset { Changeset = changeset }, options, Ct);
        var publish = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.ExecuteAsync(new PublishChangeset { Changeset = changeset }, options, Ct));
        var update = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.ExecuteAsync(
            new UpdateEntry { Entry = new EntryRef(author), Set = new JsonObject { ["email"] = "other@example.org" }, BaseRevision = 1, Target = "shared" }, options, Ct));
        Assert.Equal(author, publish.Entry);
        foreach (var problem in new[] { validation.Problem!, publish.Problem, update.Problem })
        {
            Assert.Equal("fieldConflict", problem.Reason);
            var field = Assert.Single(problem.Extensions!["fields"]!.AsArray())!;
            Assert.Equal("email", (string?)field["field"]);
            Assert.True((bool)field["withheld"]!);
            Assert.Null(field["current"]);
            Assert.Null(field["yours"]);
        }
        // A person gets both values.
        var own = await host.ExecuteAsync(new ValidateChangeset { Changeset = changeset });
        Assert.Equal($"mine@{Mark}", (string?)own.Problem!.Extensions!["fields"]![0]!["yours"]);
    }

    [Fact]
    public async Task Personal_data_in_a_later_validation_problem_is_withheld_too()
    {
        await using var host = await StartAsync();
        var schema = host.Services.GetRequiredService<SchemaRegistry>().Schema;
        var first = StoredProblem().Deserialize(Json.AroniaJsonContext.Default.Problem)!;
        var secondStored = StoredProblem();
        secondStored["extensions"] = new JsonObject
        {
            ["fields"] = new JsonArray(new JsonObject
            {
                ["field"] = "email",
                ["current"] = $"theirs@{Mark}",
                ["yours"] = $"mine@{Mark}",
            }),
        };
        var second = secondStored.Deserialize(Json.AroniaJsonContext.Default.Problem)!;
        var validation = new ChangesetValidation(false, first, "sha256:one")
        {
            Problems = [new ChangesetProblem(Guid.NewGuid(), first), new ChangesetProblem(Guid.NewGuid(), second)],
            ProblemCount = 2,
        };
        var withheld = Assert.IsType<ChangesetValidation>(EntryLoader.Withhold(Withholding, schema, validation));
        Assert.DoesNotContain(Mark, Text(withheld.Problem!), StringComparison.Ordinal);
        Assert.DoesNotContain(Mark, Text(withheld.Problems[1].Problem), StringComparison.Ordinal);
        var field = Assert.Single(withheld.Problems[1].Problem.Extensions!["fields"]!.AsArray())!;
        Assert.True((bool)field["withheld"]!);
        Assert.Null(field["current"]);
        Assert.Null(field["yours"]);
        var entry = Assert.IsType<EntryValidation>(EntryLoader.Withhold(Withholding, schema, new EntryValidation(false, first) { Problems = validation.Problems, ProblemCount = 2 }));
        Assert.DoesNotContain(Mark, Text(entry.Problem!) + Text(entry.Problems[1].Problem), StringComparison.Ordinal);
        // A person still gets the values.
        var own = Assert.IsType<ChangesetValidation>(EntryLoader.Withhold(Person, schema, validation));
        Assert.Contains(Mark, Text(own.Problems[1].Problem), StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_the_others_of_a_publish_changed_is_withheld_too()
    {
        await using var host = await StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        var author = await Entries.CreateAsync(host, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Kari", ["email"] = $"kari@{Mark}" } });
        var publish = new PublishEntry { Entry = new EntryRef(Guid.Parse(page)), With = [new EntryRef(Guid.Parse(author))] };
        var result = await host.Executor.ExecuteAsync(publish, new ExecutionOptions(Withholding) { DryRun = true }, Ct);
        Assert.True(Assert.Single(Assert.Single(result.With!).Changes, c => c.Path == "email").Withheld);
        Assert.DoesNotContain(Mark, Text(host, host.Services.GetRequiredService<OperationCatalog>().Get(typeof(PublishEntry)), result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_warning_about_one_of_the_others_of_a_publish_goes_by_its_own_type()
    {
        await using var host = await StartAsync();
        WriteWarning Warning(Guid entry, string field) => new("refNotLive", $"/fields/{field}", $"'{field}' of '{entry}' points to '{Mark}'") { Entry = entry, Target = Guid.NewGuid() };
        var (author, page) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var warnings = await PublishedAsync(host, [Warning(author, "email"), Warning(page, "email"), Warning(author, "name")]);
        Assert.Equal([false, true, true], warnings.Select(w => w.Message.Contains(Mark, StringComparison.Ordinal)));
        Assert.Equal([false, true, true], warnings.Select(w => w.Target is not null));

        async Task<IReadOnlyList<WriteWarning>> PublishedAsync(AroniaTestHost on, IReadOnlyList<WriteWarning> about)
        {
            var home = await Entries.CreateAsync(on, Entries.LandingPage("home", site: "main"));
            var result = await on.Executor.ExecuteAsync(new PublishEntry { Entry = new EntryRef(Guid.Parse(home)) }, new ExecutionOptions(Person) { DryRun = true }, Ct);
            result = result with { Entry = result.Entry with { Id = page }, With = [new PublishedWith(author, "author", null, [], false)], Warnings = about };
            return ((EntryWriteResult)EntryLoader.Withhold(Withholding, on.Services.GetRequiredService<SchemaRegistry>().View.Schema, result)!).Warnings;
        }
    }

    [Fact]
    public async Task A_replayed_result_is_withheld_as_the_first_one_was()
    {
        await using var host = await StartAsync();
        var (author, changeset) = await ConflictAsync(host);
        var write = new UpdateEntry { Entry = new EntryRef(author), Set = new JsonObject { ["internalNote"] = "Called", ["email"] = $"last@{Mark}" }, Changeset = changeset };
        var operation = host.Services.GetRequiredService<OperationCatalog>().Get(typeof(UpdateEntry));

        // The key belongs to the person, whose assistant sends the same request again.
        Assert.Contains(Mark, Text(host, operation, (await host.Executor.RunAsync(operation, write, new ExecutionOptions(Person) { IdempotencyKey = "once" }, Ct)).Result), StringComparison.Ordinal);
        var replay = await host.Executor.RunAsync(operation, write, new ExecutionOptions(Withholding) { IdempotencyKey = "once" }, Ct);

        Assert.True(replay.Replayed);
        Assert.DoesNotContain(Mark, Text(host, operation, replay.Result), StringComparison.Ordinal);
        var result = Assert.IsType<EntryWriteResult>(replay.Result);
        Assert.Equal(["email", "emailLine"], result.Entry.Withheld);
        Assert.Equal(["email"], result.Undo!.Withheld);
    }

    [Fact]
    public async Task The_undo_of_a_matched_list_carries_no_other_languages_texts()
    {
        EditedModel.Use(m => EditedModel.Field(m, "form", "inputs")["personalData"] = true);
        await using var host = await EditedModel.StartAsync();
        static JsonObject Item(string key, string label) => new()
        {
            ["key"] = key, ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = label, ["name"] = "inv-" + key },
        };
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Item("a", "Personal en a"), Item("b", "Personal en b")) },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (Guid)created["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Item("a", "Personal nb a"), Item("b", "Personal nb b")) },
        })).Expect(HttpStatusCode.Created);

        var result = await host.Executor.ExecuteAsync(new UpdateEntry
        {
            Entry = new EntryRef(id), Locale = "en", Target = "shared",
            Set = new JsonObject { ["title"] = "Changed en" },
            Ops = [new FieldOp("remove", "inputs", Key: "b")],
        }, new ExecutionOptions(Withholding), Ct);
        var json = JsonSerializer.Serialize(result, host.Services.GetRequiredService<OperationCatalog>().ResultInfo(
            host.Services.GetRequiredService<OperationCatalog>().Get(typeof(UpdateEntry))));
        foreach (var text in new[] { "Personal en a", "Personal en b", "Personal nb a", "Personal nb b" })
        {
            Assert.DoesNotContain(text, json, StringComparison.Ordinal);
        }
        Assert.Contains("inputs", result.Entry.Withheld ?? []);
        Assert.NotNull(result.Undo);
        Assert.Null(result.Undo!.Input["otherLocales"]);
        var restore = result.Undo.Input["restoreTexts"]!.AsObject();
        Assert.Equal(["nb"], restore.Select(p => p.Key));
        Assert.True(Guid.TryParse((string?)restore["nb"], out _));
    }

    [Fact]
    public async Task A_conflict_markers_reference_stubs_keep_no_title_where_the_reader_may_not_see_it()
    {
        // The referenced entry's title is personal data in the model.
        EditedModel.Use(m => EditedModel.Field(m, "author", "name")["personalData"] = true);
        await using var host = await EditedModel.StartAsync();
        var mine = await Entries.CreateAndPublishAsync(host, Entries.Author("Mine author"));
        var theirs = await Entries.CreateAndPublishAsync(host, Entries.Author("Their author"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("conflicted", "Conflicted", mine));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["author"] = theirs })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["author"] = mine })).Expect(HttpStatusCode.OK);
        // Publish a new value from the shared draft so the changeset gets a marker on the reference.
        var third = await Entries.CreateAndPublishAsync(host, Entries.Author("Third author"));
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["author"] = third })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);

        var writer = await host.Executor.ExecuteAsync(new GetEntry { Entry = new EntryRef(Guid.Parse(article)), Changeset = Guid.Parse(changeset), Locale = "en" },
            new ExecutionOptions(Withholding), Ct);
        var marker = Assert.Single(writer.Sys.Conflicts!.OfType<JsonObject>());
        Assert.False((bool?)marker["withheld"] ?? false);
        foreach (var side in new[] { "mine", "theirs" })
        {
            var stub = Assert.IsType<JsonObject>(marker[side]);
            Assert.Equal((null, null), ((string?)stub["sys"]!["title"], (string?)stub["sys"]!["url"]));
        }
        var own = await host.Executor.ExecuteAsync(new GetEntry { Entry = new EntryRef(Guid.Parse(article)), Changeset = Guid.Parse(changeset), Locale = "en" },
            new ExecutionOptions(Person), Ct);
        var visible = Assert.Single(own.Sys.Conflicts!.OfType<JsonObject>());
        Assert.Equal(("Their author", "Third author"), ((string?)visible["mine"]!["sys"]!["title"], (string?)visible["theirs"]!["sys"]!["title"]));
    }

    /// <summary>The result types with field values, or with words about them, that <c>EntryLoader.Withhold</c> has a case for.</summary>
    private static readonly HashSet<string> Withheld = new(StringComparer.Ordinal)
    {
        "EntryView", "EntryReads", "EntryWriteResult", "ComponentResult", "VersionView", "EntryDiff", "DraftDiscardResult", "ChangesetView", "ChangesetDiff",
        "ChangesetValidation", "EntryValidation", "ChangesetPublishResult", "ChangesetScheduleResult", "ChangesetUpdateScheduledResult", "PlanApplyResult", "RunView", "RunList", "SyncResult", "DeliveryView", "DeliveryList",
        "EntryList", "EntrySearchResult", "RedirectList", "AddressCheck", "ReferenceList", "CommentList", "CommentView",
        "HandlerList", "HandlerFailureList", "HandlerSkipResult", "JobDetail", "JobList", "JobRunView",
        "WebhookCreated", "WebhookList", "WebhookView",
    };

    /// <summary>The result types that carry JSON or warnings of something else, or withhold where they are made.</summary>
    private static readonly Dictionary<string, string> Others = new(StringComparer.Ordinal)
    {
        ["SyncChanges"] = "scrubbed where it is read",
        ["EntryEventList"] = "events carry keys and ids, never field values",
        ["EventList"] = "events carry keys and ids, never field values",
        ["EnvironmentView"] = "the host's own state",
        ["SystemStatus"] = "the host's own state",
        ["PasskeyCreationOptions"] = "the browser's passkey options",
        ["SchemaResult"] = "the model",
    };

    [Fact]
    public async Task Every_result_type_that_can_carry_field_values_is_one_that_withholds_them()
    {
        await using var host = await StartAsync();
        var carrying = host.Services.GetRequiredService<OperationCatalog>().Operations.Select(o => o.ResultType).Distinct()
            .Where(t => Carries(t, [])).Select(t => t.Name).Order(StringComparer.Ordinal).ToList();

        var unlisted = string.Join(", ", carrying.Where(t => !Withheld.Contains(t) && !Others.ContainsKey(t)));
        Assert.True(unlisted.Length == 0, $"Give each a case in EntryLoader.Withhold, or say here why it needs none: {unlisted}");
        var gone = string.Join(", ", Withheld.Concat(Others.Keys).Except(carrying));
        Assert.True(gone.Length == 0, $"Listed, but no result carries values through them: {gone}");
    }

    /// <summary>One of each listed type, with a marked value wherever the type has room for one, so a type without its case fails here.</summary>
    [Fact]
    public async Task Each_listed_result_type_is_returned_without_the_values_it_carries()
    {
        await using var host = await StartAsync();
        var schema = host.Services.GetRequiredService<SchemaRegistry>().Schema;
        var operations = host.Services.GetRequiredService<OperationCatalog>().Operations.Where(o => Withheld.Contains(o.ResultType.Name)).DistinctBy(o => o.ResultType).ToList();
        Assert.Equal(Withheld.Order(StringComparer.Ordinal), operations.Select(o => o.ResultType.Name).Order(StringComparer.Ordinal));

        Assert.All(operations, operation =>
        {
            var result = Make(operation.ResultType, operation.ResultType, "", 0);
            Assert.Contains(Mark, Text(host, operation, result), StringComparison.Ordinal);
            var shown = EntryLoader.Withhold(Withholding, schema, result);
            Assert.DoesNotContain(Mark, Text(host, operation, shown), StringComparison.Ordinal);
            Assert.Equal(Text(host, operation, shown), Text(host, operation, EntryLoader.Withhold(Withholding, schema, shown)));
            Assert.Same(result, EntryLoader.Withhold(Person, schema, result));
        });
    }

    private const string Refusal = $"'email' is \"kari@{Mark}\", like another entry";

    private static JsonObject StoredProblem() => new()
    {
        ["code"] = "validation", ["reason"] = "fieldInvalid", ["title"] = "It can't be published", ["detail"] = Refusal,
        ["errors"] = new JsonArray(new JsonObject { ["pointer"] = "/fields/email", ["code"] = "notUnique", ["message"] = Refusal }),
    };

    /// <summary>How deep <see cref="Make"/> fills a value in: past a lease's actor in a list of entries with their locales.</summary>
    private const int Deepest = 10;

    /// <summary>A value of a type with every property set: the author's email and text that names it where values and messages go.</summary>
    private static object? Make(Type type, Type owner, string name, int depth)
    {
        if (name == "LastStatus")
        {
            return null; // without one, the delivery's error is an exception's text
        }
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string))
        {
            return name switch
            {
                "Message" or "Detail" or "Error" or "LastResponse" or "LastError" => Refusal,
                "DisabledReason" => WebhookRules.Disabled(3, TimeSpan.FromDays(1), Refusal),
                "Reason" when owner == typeof(PlanSkipped) => Refusal,
                "Reason" when owner == typeof(Sync.SyncConflict) => "invalid",
                "Type" or "EntryType" => "author",
                "Quote" or "Before" or "After" when owner == typeof(CommentAnchor) => $"kari@{Mark}",
                "Path" => owner == typeof(FieldChange) || owner == typeof(CommentAnchor) ? "email" : "/fields/email",
                _ => "x",
            };
        }
        if (type == typeof(Problem))
        {
            return StoredProblem().Deserialize(Json.AroniaJsonContext.Default.Problem);
        }
        if (typeof(JsonNode).IsAssignableFrom(type))
        {
            return name switch
            {
                "Conflicts" => new JsonArray(new JsonObject { ["field"] = "email", ["theirs"] = $"theirs@{Mark}", ["mine"] = $"mine@{Mark}" }),
                "Fields" => new JsonObject { ["name"] = "Kari", ["email"] = $"kari@{Mark}" },
                "Input" when owner == typeof(UndoCall) => new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari", ["email"] = $"kari@{Mark}" } },
                "Before" or "After" => JsonValue.Create($"kari@{Mark}"),
                "Problem" or "Failure" or "PublishUntilFailed" => StoredProblem(),
                "Result" when owner == typeof(RunView) => new JsonObject
                {
                    ["warnings"] = new JsonArray(new JsonObject { ["code"] = "fieldInvalid", ["path"] = "/fields/email", ["message"] = Refusal }),
                    ["skipped"] = new JsonArray(new JsonObject { ["reason"] = Refusal }),
                },
                _ => type == typeof(JsonArray) ? new JsonArray() : new JsonObject(),
            };
        }
        if (type.IsEnum || type.IsValueType)
        {
            return Activator.CreateInstance(type);
        }
        if (typeof(IEnumerable).IsAssignableFrom(type))
        {
            var items = type.IsArray ? [type.GetElementType()!] : type.GetGenericArguments();
            if (items.Length != 1)
            {
                return Activator.CreateInstance(type.IsInterface ? typeof(Dictionary<,>).MakeGenericType(items) : type);
            }
            var one = depth < Deepest ? Make(items[0], owner, name, depth + 1) : null;
            var list = Array.CreateInstance(items[0], one is null ? 0 : 1);
            if (one is not null)
            {
                list.SetValue(one, 0);
            }
            return list;
        }
        if (depth >= Deepest)
        {
            return null;
        }
        var constructor = type.GetConstructors().Where(c => c.GetParameters() is not [var only] || only.ParameterType != type).MaxBy(c => c.GetParameters().Length)!;
        var made = constructor.Invoke([.. constructor.GetParameters().Select(p => Make(p.ParameterType, type, p.Name!, depth + 1))]);
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite && !constructor.GetParameters().Any(c => c.Name == p.Name)))
        {
            property.SetValue(made, Make(property.PropertyType, type, property.Name, depth + 1));
        }
        return made;
    }

    /// <summary>A run that stopped on something unexpected keeps a code, a title and perhaps a detail, and no errors.</summary>
    [Fact]
    public async Task A_runs_problem_of_a_code_and_a_title_is_read_as_it_is()
    {
        await using var host = await StartAsync();
        var now = host.Clock.GetUtcNow();
        var stopped = new JsonObject { ["code"] = "internal", ["title"] = "Something went wrong", ["detail"] = "An unexpected error stopped the run." };
        var unknown = new RunRow(Guid.CreateVersion7(now), "example.none", Person, RunStates.Queued, [], [], [], null, null, false, 0, null, now, now, null);
        var failed = unknown with { Id = Guid.CreateVersion7(now), State = RunStates.Failed, Problem = stopped, FinishedAt = now };
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Operations.InsertRunAsync(unknown, null, Ct);
            await session.Operations.InsertRunAsync(failed, null, Ct);
            await session.CommitAsync(Ct);
        }
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);

        var listed = (await host.Executor.ExecuteAsync(new ListRuns(), new ExecutionOptions(Withholding), Ct)).Items;
        Assert.Equal(2, listed.Count);
        foreach (var run in listed)
        {
            var own = await host.Executor.ExecuteAsync(new GetRun { Run = run.Id }, new ExecutionOptions(Person), Ct);
            var read = await host.Executor.ExecuteAsync(new GetRun { Run = run.Id }, new ExecutionOptions(Withholding), Ct);
            Assert.Equal("internal", (string?)own.Problem!["code"]);
            Assert.False(own.Problem.ContainsKey("errors"));
            Assert.All([read, run], r => Assert.True(JsonNode.DeepEquals(own.Problem, r.Problem), r.Problem?.ToJsonString()));
        }
    }

    /// <summary>A receiver whose answer isn't HTTP: the exception about it quotes what it sent.</summary>
    [Fact]
    public async Task A_disabled_webhooks_reason_is_told_without_what_its_receiver_answered()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var answering = Task.Run(async () =>
        {
            while (true)
            {
                stop.Token.ThrowIfCancellationRequested();
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                await using var stream = client.GetStream();
                await ReadRequestAsync(stream, stop.Token);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"kari@{Mark}\r\n\r\n"), stop.Token);
            }
        }, Ct);
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>(), configuration: new Dictionary<string, string?>
        {
            ["Aronia:Webhooks:FailureThreshold"] = "1", ["Aronia:Webhooks:FailurePeriod"] = "00:00:00",
        });
        var id = (await host.ExecuteAsync(new CreateWebhook { Name = "search", Url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/", Events = ["entry.published"] })).Webhook.Id;
        await host.PublishAsync((await host.ExecuteAsync(new CreateEntry { Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Kari" } })).Entry.Id);
        var own = await host.ExecuteAsync(new GetWebhook { Webhook = id });
        await host.WaitForEventsAsync(Ct);
        for (var i = 0; i < 200 && own.Enabled; i++)
        {
            await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
            await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct);
            own = await host.ExecuteAsync(new GetWebhook { Webhook = id });
            await Task.Delay(own.Enabled ? 50 : 0, Ct);
        }
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answering);
        Assert.Contains(Mark, own.DisabledReason, StringComparison.Ordinal);

        // Every operation about webhooks, in its result or its problem.
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        var shown = new List<string>();
        foreach (var operation in catalog.Operations.Where(o => o.Name.StartsWith("webhooks.", StringComparison.Ordinal)))
        {
            foreach (var actor in new[] { Withholding, Person })
            {
                var input = JsonNode.Parse(operation.Metadata.Examples[0].Input)!.AsObject();
                if (input.ContainsKey("webhook"))
                {
                    input["webhook"] = id.ToString();
                }
                if (input.ContainsKey("delivery"))
                {
                    input["delivery"] = (await host.ExecuteAsync(new ListDeliveries { Webhook = id })).Items[0].Id.ToString();
                }
                if (operation.Name == "webhooks.create")
                {
                    input["name"] = "search";
                }
                if (operation.Name == "webhooks.update")
                {
                    input = new JsonObject { ["webhook"] = id.ToString(), ["types"] = new JsonArray("author") };
                }
                string answer;
                try
                {
                    var ran = await host.Executor.RunAsync(operation, host.Executor.BindInput(operation, input), new ExecutionOptions(actor, DryRun: operation.Metadata.Effect != Effect.Read), Ct);
                    answer = Text(host, operation, ran.Result);
                }
                catch (ProblemException ex)
                {
                    answer = Text(ex.Problem);
                }
                if (actor == Person && answer.Contains(Mark, StringComparison.Ordinal))
                {
                    shown.Add(operation.Name);
                }
                Assert.True(actor == Person || !answer.Contains(Mark, StringComparison.Ordinal), $"{operation.Name}: {answer}");
            }
        }
        Assert.Superset(new HashSet<string> { "webhooks.get", "webhooks.list", "webhooks.update", "webhooks.deliveries" }, shown.ToHashSet());

        // The rest of the reason stays.
        var read = await host.Executor.ExecuteAsync(new GetWebhook { Webhook = id }, new ExecutionOptions(Withholding), Ct);
        Assert.Equal($"Disabled after 1 or more failed attempts in a row over at least 00:00:00 (the last: {EntryLoader.WithheldText}).", read.DisabledReason);

        // A person's result, kept under their key, for the withholding actor.
        var update = catalog.Get(typeof(UpdateWebhook));
        var write = new UpdateWebhook { Webhook = id, Types = ["author"] };
        Assert.Contains(Mark, Text(host, update, (await host.Executor.RunAsync(update, write, new ExecutionOptions(Person) { IdempotencyKey = "once" }, Ct)).Result), StringComparison.Ordinal);
        var replay = await host.Executor.RunAsync(update, write, new ExecutionOptions(Withholding) { IdempotencyKey = "once" }, Ct);
        Assert.True(replay.Replayed);
        Assert.DoesNotContain(Mark, Text(host, update, replay.Result), StringComparison.Ordinal);

        // No event says it, so neither do the change feed, webhooks or event handlers.
        Assert.Equal(0, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.events WHERE payload::text LIKE '%{Mark}%'"));

        // A reason as an earlier version stored it.
        await Database.ExecuteAsync(host, $"UPDATE aronia.webhooks SET disabled_reason = 'Disabled after 20 failed attempts in a row (the last: kari@{Mark}).' WHERE id = '{id}'");
        read = await host.Executor.ExecuteAsync(new GetWebhook { Webhook = id }, new ExecutionOptions(Withholding), Ct);
        Assert.Equal($"Disabled after 20 failed attempts in a row (the last: {EntryLoader.WithheldText}).", read.DisabledReason);
    }

    private static bool Carries(Type type, HashSet<Type> seen)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (typeof(JsonNode).IsAssignableFrom(type) || type == typeof(JsonElement) || type == typeof(Problem) || type == typeof(FieldChange) || type == typeof(WriteWarning)
            || type == typeof(Sync.SyncConflict) || type == typeof(PlanSkipped) || type == typeof(HandlerFailureView) || type == typeof(CommentAnchor))
        {
            return true;
        }
        if (typeof(IEnumerable).IsAssignableFrom(type) && type != typeof(string))
        {
            return (type.IsArray ? [type.GetElementType()!] : type.GetGenericArguments()).Any(t => Carries(t, seen));
        }
        return type.Namespace?.StartsWith("Aronia", StringComparison.Ordinal) == true && !type.IsEnum && seen.Add(type)
            && type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Any(p => Carries(p.PropertyType, seen));
    }

    /// <summary>Reads a request's headers and its whole declared body, so the connection isn't closed with unread bytes still arriving.</summary>
    private static async Task ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var pending = new List<byte>();
        int headerEnd;
        while ((headerEnd = FindHeaderEnd()) < 0)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                return;
            }
            pending.AddRange(buffer.AsSpan(0, read).ToArray());
        }
        var headers = Encoding.ASCII.GetString([.. pending[..headerEnd]]);
        var contentLength = 0;
        foreach (var line in headers.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                contentLength = int.Parse(line["Content-Length:".Length..].Trim(), CultureInfo.InvariantCulture);
            }
        }
        var remaining = contentLength - (pending.Count - headerEnd - 4);
        while (remaining > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), ct);
            if (read == 0)
            {
                return;
            }
            remaining -= read;
        }

        int FindHeaderEnd()
        {
            for (var i = 0; i + 3 < pending.Count; i++)
            {
                if (pending[i] == '\r' && pending[i + 1] == '\n' && pending[i + 2] == '\r' && pending[i + 3] == '\n')
                {
                    return i;
                }
            }
            return -1;
        }
    }
}
