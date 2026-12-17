using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Testing;
using Aronia.TestModel;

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

    private static Task<AroniaTestHost> StartAsync() => AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());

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

        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in host.Services.GetRequiredService<OperationCatalog>().Operations.Where(o => o.Metadata.Examples.Count > 0))
        {
            foreach (var inChangeset in new[] { true, false })
            {
                var answer = await AnswerAsync(operation, Withholding, inChangeset);
                Assert.False(answer?.Contains(Mark, StringComparison.Ordinal) == true, $"{operation.Name}: {answer}");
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
            "entries.get", "entries.update", "entries.replacePart", "entries.diff", "entries.getVersion",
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
        Assert.Equal(["email"], result.Entry.Withheld);
        Assert.Equal(["email"], result.Undo!.Withheld);
    }

    /// <summary>The result types with field values, or with words about them, that <c>EntryLoader.Withhold</c> has a case for.</summary>
    private static readonly HashSet<string> Withheld = new(StringComparer.Ordinal)
    {
        "EntryView", "EntryWriteResult", "ComponentResult", "VersionView", "EntryDiff", "DraftDiscardResult", "ChangesetView", "ChangesetDiff",
        "ChangesetValidation", "ChangesetPublishResult", "ChangesetScheduleResult", "PlanApplyResult", "RunView", "RunList", "SyncResult", "DeliveryView", "DeliveryList",
    };

    /// <summary>The result types that carry JSON or warnings of something else, or withhold where they are made.</summary>
    private static readonly Dictionary<string, string> Others = new(StringComparer.Ordinal)
    {
        ["SyncChanges"] = "scrubbed where it is read",
        ["EntryEventList"] = "events carry keys and ids, never field values",
        ["EnvironmentView"] = "the host's own state",
        ["SystemStatus"] = "the host's own state",
        ["JobDetail"] = "a job's input and output",
        ["JobList"] = "a job's input and output",
        ["JobRunView"] = "a job's input and output",
        ["PasskeyCreationOptions"] = "the browser's passkey options",
        ["SchemaResult"] = "the model",
        ["WebhookCreated"] = "a webhook's settings",
        ["WebhookList"] = "a webhook's settings",
        ["WebhookView"] = "a webhook's settings",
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

    private static bool Carries(Type type, HashSet<Type> seen)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (typeof(JsonNode).IsAssignableFrom(type) || type == typeof(JsonElement) || type == typeof(Problem) || type == typeof(FieldChange) || type == typeof(WriteWarning)
            || type == typeof(Sync.SyncConflict))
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
}
