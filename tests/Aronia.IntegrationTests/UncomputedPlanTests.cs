using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Operations.Schema;
using Aronia.Problems;
using Aronia.Serialization;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// A plan that builds published documents again while a computed getter throws for some of them is refused once, with every such
/// entry counted and the fields whose getters threw named, and nothing is applied (#704).
/// </summary>
public sealed class UncomputedPlanTests
{
    private const string Mark = "nordmann.example";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Which names the getter of <c>card</c> throws for. The model keeps the instance, so a running host follows it.</summary>
    private sealed class Getter
    {
        public bool Throws { get; set; } = true;

        public JsonObject Compute(Author author, bool initials)
        {
            var values = new JsonObject();
            Exception? failure = null;
            try
            {
                values["card"] = Throws && author.Name.StartsWith("Unlucky", StringComparison.Ordinal)
                    ? throw new DivideByZeroException($"No card for {author.Name} <{author.Email}>")
                    : $"card of {author.Name}";
            }
            catch (DivideByZeroException ex)
            {
                failure = ComputedFailure.Add(failure, ex, "card");
            }
            if (initials)
            {
                values["initials"] = author.Name[..1];
            }
            if (failure is not null)
            {
                ComputedFailure.Throw(failure);
            }
            return values;
        }
    }

    /// <summary>The hosts started from now on have a computed <c>card</c> (and with <paramref name="initials"/>, another value) on authors, or none.</summary>
    private static void UseCard(Getter? getter, bool initials = false, Action<JsonObject>? edit = null)
    {
        var own = TestModel.TestModel.Model.Find<Author>()!;
        var info = new ContentTypeInfo<Author>(own.Key, own.ToFields, own.FromFields, getter is null ? null : a => getter.Compute(a, initials));
        EditedModel.Use(m =>
        {
            if (getter is not null)
            {
                var computed = new JsonArray(Computed("card"));
                if (initials)
                {
                    computed.Add((JsonNode)Computed("initials"));
                }
                SchemaPlanTests.Type(m, "author")["computed"] = computed;
            }
            else
            {
                SchemaPlanTests.Type(m, "author")["computed"] = new JsonArray();
            }
            edit?.Invoke(m);
        }, info);

        static JsonObject Computed(string key) => new() { ["key"] = key, ["kind"] = "text", ["format"] = null, ["nullable"] = false };
    }

    private static async Task<List<string>> PublishAsync(AroniaTestHost host, params string[] names)
    {
        var ids = new List<string>();
        foreach (var name in names)
        {
            var body = Entries.Author(name);
            body["fields"]!.AsObject().Remove("bio");
            body["fields"]!["email"] = $"kari@{Mark}";
            ids.Add(await Entries.CreateAndPublishAsync(host, body));
        }
        return ids;
    }

    private static Task<long> RevisionsAsync(AroniaTestHost host) => Database.ScalarAsync(host, "SELECT count(*) FROM aronia.schema_revisions");

    private static async Task<string> RefusesToStartAsync(AroniaTestHost host) => (await Assert.ThrowsAnyAsync<Exception>(() => host.RestartAsync())).ToString();

    [Fact]
    public async Task Every_failing_entry_is_named_by_one_start_and_nothing_is_applied()
    {
        UseCard(null);
        await using var older = await EditedModel.StartAsync();
        var ids = await PublishAsync(older, "Unlucky Kari", "Ola", "Unlucky Per");
        var revisions = await RevisionsAsync(older);

        UseCard(new Getter());
        var error = await RefusesToStartAsync(older);
        Assert.Contains("'author' can't compute 'card' of 2 published entries", error, StringComparison.Ordinal);
        Assert.Contains(ids[0], error, StringComparison.Ordinal);
        Assert.Contains(ids[2], error, StringComparison.Ordinal);
        Assert.DoesNotContain(ids[1], error, StringComparison.Ordinal);
        Assert.Contains("DivideByZeroException: No card for Unlucky", error, StringComparison.Ordinal);
        Assert.Contains("Nothing was changed.", error, StringComparison.Ordinal);
        Assert.Contains("on a host with the model that is applied now", error, StringComparison.Ordinal);
        Assert.Equal(revisions, await RevisionsAsync(older));

        // As the message says: corrected on a host with the applied model, the new one starts.
        UseCard(null);
        await using var again = await older.RestartAsync();
        foreach (var id in new[] { ids[0], ids[2] })
        {
            (await Cs.PatchAsync(again, id, null, new JsonObject { ["name"] = "Lucky " + id[^4..] })).Expect(HttpStatusCode.OK);
            (await again.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        }
        UseCard(new Getter());
        await using var host = await again.RestartAsync();
        var fields = (await host.Query.GetJson($"entries/{ids[0]}?site=main&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal($"card of Lucky {ids[0][^4..]}", (string?)fields["card"]);
    }

    /// <summary>
    /// A host that runs with the plan pending (or a getter whose body alone changed since the documents were built) lists them without
    /// applying: in <c>schema.plan</c>, a dry run and an apply. What the getter's exception says is in the refusal, never in the plan.
    /// </summary>
    [Fact]
    public async Task The_plan_and_a_dry_run_count_them_all_and_name_only_the_field_that_threw()
    {
        var getter = new Getter { Throws = false };
        UseCard(getter, initials: true);
        await using var host = await EditedModel.StartAsync();
        var ids = await PublishAsync(host, [.. Enumerable.Range(1, 8).Select(i => $"Unlucky {i}"), "Ola"]);
        var failing = ids[..8].Order(StringComparer.Ordinal).ToList();
        getter.Throws = true;
        var applied = JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT manifest::text FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1"))!)!.AsObject();
        SchemaPlanTests.Type(applied, "author")["computed"] = new JsonArray();
        applied["hash"] = "sha256:older";
        await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", applied.ToJsonString());

        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
        var step = Assert.Single(plan["steps"]!.AsArray(), s => !(bool)s!["supported"]!)!;
        Assert.Equal(8, (int)step["affectedCount"]!);
        Assert.Equal(failing, step["affected"]!.AsArray().Select(a => (string)a!).Order(StringComparer.Ordinal));
        var description = (string)step["description"]!;
        Assert.Contains($"can't compute 'card' of 8 published entries: {string.Join(", ", failing.Take(5))} and 3 more (the first threw DivideByZeroException)", description, StringComparison.Ordinal);
        Assert.DoesNotContain("initials", description, StringComparison.Ordinal);
        Assert.DoesNotContain(Mark, plan.ToJsonString(), StringComparison.Ordinal);

        foreach (var dryRun in new[] { true, false })
        {
            var problem = await RefusedAsync(host, Actor.LocalDeveloper("test"), dryRun);
            Assert.Equal((ProblemCode.Usage, "notSupported"), (problem.Code, problem.Reason));
            Assert.Contains("8 published entries", problem.Detail, StringComparison.Ordinal);
            Assert.Contains(Mark, problem.Detail, StringComparison.Ordinal);
            Assert.Equal(failing, problem.Errors.Where(e => e.Entry is not null).Select(e => e.Entry!.Value.ToString()).Order(StringComparer.Ordinal));

            var withheld = await RefusedAsync(host, Actor.LocalDeveloper("test") with { WithholdsPersonalData = true }, dryRun);
            Assert.DoesNotContain(Mark, JsonSerializer.Serialize(withheld, AroniaJsonContext.Default.Problem), StringComparison.Ordinal);
        }
        Assert.Equal(1, await RevisionsAsync(host));
    }

    private static async Task<Problem> RefusedAsync(AroniaTestHost host, Actor actor, bool dryRun) =>
        (await Assert.ThrowsAsync<ProblemException>(() =>
            host.Executor.ExecuteAsync(new ApplySchema(), new ExecutionOptions(actor, dryRun), Ct))).Problem;

    /// <summary>The same for a plan that builds the documents for another reason: a renamed field, or a first localized field, which makes variants.</summary>
    [Theory]
    [InlineData("rename")]
    [InlineData("variants")]
    public async Task A_plan_that_projects_again_for_another_reason_says_the_same(string reason)
    {
        Action<JsonObject> Older() => m =>
        {
            var author = SchemaPlanTests.Type(m, "author");
            var bio = (JsonObject)author["fields"]!.AsArray().Single(f => (string?)f!["key"] == "bio")!;
            if (reason == "rename")
            {
                bio["key"] = "about";
            }
            else
            {
                bio["localized"] = false;
            }
        };
        Action<JsonObject>? newer = reason == "rename"
            ? m => SchemaPlanTests.Type(m, "author")["fields"]!.AsArray().Single(f => (string?)f!["key"] == "bio")!["renamedFrom"] = new JsonArray("about")
            : null;
        var getter = new Getter { Throws = false };
        UseCard(getter, edit: Older());
        await using var older = await EditedModel.StartAsync();
        var ids = await PublishAsync(older, "Unlucky Kari", "Ola", "Unlucky Per");

        UseCard(new Getter(), edit: newer);
        var error = await RefusesToStartAsync(older);
        Assert.Contains("'author' can't compute 'card' of 2 published entries", error, StringComparison.Ordinal);
        Assert.Contains(ids[0], error, StringComparison.Ordinal);
        Assert.Contains(ids[2], error, StringComparison.Ordinal);
    }

    /// <summary>Pages that are only routed again are known as they are written, so those are collected while the plan applies.</summary>
    [Fact]
    public async Task Pages_routed_again_are_counted_while_the_plan_applies()
    {
        var own = TestModel.TestModel.Model.Find<Article>()!;
        var throws = false;
        var info = new ContentTypeInfo<Article>(own.Key, own.ToFields, own.FromFields,
            a => throws && a.Heading.StartsWith("Unlucky", StringComparison.Ordinal)
                ? throw new DivideByZeroException("no line")
                : new JsonObject { ["memberNoteLine"] = null, ["editorNoteLine"] = null, ["seoLine"] = null });
        EditedModel.Use(m => Docs(m)["urlStrategy"] = "localePrefixExceptDefault", info);
        await using var older = await EditedModel.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(older);
        var first = await Entries.CreateAndPublishAsync(older, Entries.Article("first", "Unlucky first", author, root));
        var second = await Entries.CreateAndPublishAsync(older, Entries.Article("second", "Unlucky second", author, root));
        var revisions = await RevisionsAsync(older);
        throws = true;

        EditedModel.Use(_ => { }, info);
        var error = await RefusesToStartAsync(older);
        Assert.Contains("can't compute 'editorNoteLine', 'memberNoteLine', 'seoLine' of 2 published entries", error, StringComparison.Ordinal);
        Assert.Contains(first, error, StringComparison.Ordinal);
        Assert.Contains(second, error, StringComparison.Ordinal);
        Assert.Equal(revisions, await RevisionsAsync(older));

        static JsonObject Docs(JsonObject manifest) => (JsonObject)manifest["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!;
    }
}
