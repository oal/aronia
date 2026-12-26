using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Schema;
using Aronia.Problems;
using Aronia.Schema;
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
    internal sealed class Getter
    {
        public bool Throws { get; set; } = true;

        /// <summary>How long each computation takes, to overlap a check with a host's work.</summary>
        public TimeSpan Delay { get; set; }

        /// <summary>Told as a slow computation starts.</summary>
        public Action? Computing { get; set; }

        public JsonObject Compute(Author author, bool initials)
        {
            if (Delay > TimeSpan.Zero)
            {
                Computing?.Invoke();
                Thread.Sleep(Delay);
            }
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
    internal static void UseCard(Getter? getter, bool initials = false, Action<JsonObject>? edit = null, params IContentTypeInfo[] others)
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
        }, [info, .. others]);

        static JsonObject Computed(string key) => new() { ["key"] = key, ["kind"] = "text", ["format"] = null, ["nullable"] = false };
    }

    internal static async Task<List<string>> PublishAsync(AroniaTestHost host, params string[] names)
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

        var access = new AccessOptions { Roles = { ["deployer"] = [Permissions.SchemaApply] } };
        foreach (var dryRun in new[] { true, false })
        {
            var problem = await RefusedAsync(host, Actor.LocalDeveloper("test"), dryRun);
            Assert.Equal((ProblemCode.Usage, "notSupported"), (problem.Code, problem.Reason));
            Assert.Contains("8 published entries", problem.Detail, StringComparison.Ordinal);
            Assert.Contains(Mark, problem.Detail, StringComparison.Ordinal);
            Assert.Equal(failing, problem.Errors.Where(e => e.Entry is not null).Select(e => e.Entry!.Value.ToString()).Order(StringComparer.Ordinal));

            foreach (var actor in new[]
            {
                Actor.LocalDeveloper("test") with { WithholdsPersonalData = true },
                Actor.LocalDeveloper("test") with { Permissions = [Permissions.SchemaApply] },
                // Applies everywhere and reads the content of one site only.
                Actor.ForUser("nils@example.com", access, ["*"]).WithGrants(
                    [new GrantedRole("deployer", GrantLimits.None), new GrantedRole("viewer", new GrantLimits { Site = "main" })], access),
            })
            {
                var withheld = await RefusedAsync(host, actor, dryRun);
                Assert.Equal("notSupported", withheld.Reason);
                Assert.DoesNotContain(Mark, JsonSerializer.Serialize(withheld, AroniaJsonContext.Default.Problem), StringComparison.Ordinal);
            }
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
        await Entries.CreateAndPublishAsync(older, Entries.LandingPage("stored", "stored", "main"));

        getter.Throws = true;
        UseCard(getter, edit: newer);
        var error = await RefusesToStartAsync(older);
        Assert.Contains("'author' can't compute 'card' of 2 published entries", error, StringComparison.Ordinal);
        Assert.Contains(ids[0], error, StringComparison.Ordinal);
        Assert.Contains(ids[2], error, StringComparison.Ordinal);

        // A destructive step holds the plan, so the host runs on the newer model and schema.plan answers.
        getter.Throws = false;
        UseCard(getter, edit: m =>
        {
            newer?.Invoke(m);
            var fields = SchemaPlanTests.Type(m, "landingPage")["fields"]!.AsArray();
            fields.Remove(fields.Single(f => (string?)f!["key"] == "tagline"));
        });
        await using var held = await older.RestartAsync();
        getter.Throws = true;
        var plan = (await held.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
        var step = Assert.Single(plan["steps"]!.AsArray(), s => !(bool)s!["supported"]!)!;
        Assert.Equal(2, (int)step["affectedCount"]!);
        Assert.Contains("'author' can't compute 'card' of 2 published entries", (string)step["description"]!, StringComparison.Ordinal);
    }

    /// <summary>A rename of a plain object's field builds two types' documents in one step: each is counted, and none is left for a later try.</summary>
    [Fact]
    public async Task Types_that_share_a_step_are_all_refused_by_it()
    {
        var authors = new Getter { Throws = false };
        var pages = new PageGetter();
        UseBoth(authors, pages, edit: null);
        await using var host = await EditedModel.StartAsync();
        var people = await PublishAsync(host, "Unlucky Kari", "Ola", "Unlucky Per");
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("root", "Lucky", "main"));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("page", "Unlucky page", "main", root));
        authors.Throws = pages.Throws = true;

        var applied = JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT manifest::text FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1"))!)!.AsObject();
        var label = LinkItemFields(applied).Single(f => (string?)f!["key"] == "caption")!;
        label["key"] = "label";
        label.AsObject().Remove("renamedFrom");
        applied["hash"] = "sha256:older";
        await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", applied.ToJsonString());

        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
        var step = Assert.Single(plan["steps"]!.AsArray(), s => !(bool)s!["supported"]!)!;
        AssertBoth((string)step["description"]!);
        Assert.Equal(3, (int)step["affectedCount"]!);
        Assert.Equal(new[] { people[0], people[2], page }.Order(StringComparer.Ordinal), step["affected"]!.AsArray().Select(a => (string)a!).Order(StringComparer.Ordinal));

        var problem = await RefusedAsync(host, Actor.LocalDeveloper("test"), dryRun: false);
        AssertBoth(problem.Detail!);
        Assert.Contains("'author' first threw DivideByZeroException", problem.Detail, StringComparison.Ordinal);
        Assert.Contains("'landingPage' first threw InvalidOperationException: no page line", problem.Detail, StringComparison.Ordinal);

        void AssertBoth(string text)
        {
            Assert.Contains("'author' can't compute 'card' of 2 published entries", text, StringComparison.Ordinal);
            Assert.Contains("'landingPage' can't compute 'headingUpper', 'words' of 1 published entry", text, StringComparison.Ordinal);
        }
    }

    /// <summary>Whether the landing page's computed values throw for a heading that starts with "Unlucky".</summary>
    private sealed class PageGetter
    {
        public bool Throws { get; set; }

        public JsonObject Compute(LandingPage page) => Throws && page.Heading.StartsWith("Unlucky", StringComparison.Ordinal)
            ? throw new InvalidOperationException("no page line")
            : new JsonObject { ["words"] = 0, ["headingUpper"] = page.Heading };
    }

    private static JsonArray LinkItemFields(JsonObject manifest) =>
        manifest["objects"]!.AsArray().Single(o => (string?)o!["name"] == "LinkItem")!["fields"]!.AsArray();

    /// <summary>Authors hold a <c>LinkItem</c>, as landing pages do, whose label is renamed to caption; both types' getters are given.</summary>
    private static void UseBoth(Getter authors, PageGetter pages, Action<JsonObject>? edit)
    {
        var own = TestModel.TestModel.Model.Find<LandingPage>()!;
        UseCard(authors, edit: m =>
        {
            var label = LinkItemFields(m).Single(f => (string?)f!["key"] == "label")!;
            label["key"] = "caption";
            label["renamedFrom"] = new JsonArray("label");
            SchemaPlanTests.Type(m, "author")["fields"]!.AsArray().Add(JsonNode.Parse("""
                { "key": "link", "kind": "object", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "object": "LinkItem" }
                """));
            edit?.Invoke(m);
        }, others: new ContentTypeInfo<LandingPage>(own.Key, own.ToFields, own.FromFields, pages.Compute));
    }

    /// <summary>A page can move with another type's reroute, which no step says: the plan is refused all the same, and stays short.</summary>
    [Fact]
    public void A_type_no_step_projects_is_refused_too_and_a_long_message_is_cut()
    {
        var model = ContentSchema.Parse(TestModel.TestModel.ManifestJson);
        var uncomputed = new UncomputedEntries();
        uncomputed.Note("landingPage", ["words"], Guid.CreateVersion7(), new InvalidOperationException(new string('x', 10_000)));
        var plan = new SchemaPlan
        {
            FromHash = "sha256:from",
            ToHash = "sha256:to",
            Steps =
            [
                new SchemaStep { Kind = SchemaStepKind.AddType, Description = "Add", ConsumerSafe = true },
                new SchemaStep { Kind = SchemaStepKind.Route, Description = "Route", ConsumerSafe = false, Actions = [new SchemaAction { Kind = SchemaActionKind.RerouteType, Type = "article" }] },
            ],
        };

        var step = SchemaAnalysis.Refuse(plan, uncomputed, model, reroutes: true).Steps[1];

        Assert.False(step.Supported);
        Assert.Equal(1, step.AffectedCount);
        Assert.Contains("'landingPage' can't compute 'words' of 1 published entry", step.Description, StringComparison.Ordinal);
        Assert.True(step.Thrown!.Length < 400);
    }

    /// <summary>Pages that are only routed again are known as they are written, so those are collected while the plan applies.</summary>
    [Fact]
    public async Task Pages_routed_again_are_counted_while_the_plan_applies()
    {
        var own = TestModel.TestModel.Model.Find<Article>()!;
        var landing = TestModel.TestModel.Model.Find<LandingPage>()!;
        var pages = new PageGetter();
        var pageInfo = new ContentTypeInfo<LandingPage>(landing.Key, landing.ToFields, landing.FromFields, pages.Compute);
        var throws = false;
        var info = new ContentTypeInfo<Article>(own.Key, own.ToFields, own.FromFields,
            a => throws && a.Heading.StartsWith("Unlucky", StringComparison.Ordinal)
                ? throw new DivideByZeroException("no line")
                : new JsonObject { ["memberNoteLine"] = null, ["editorNoteLine"] = null, ["seoLine"] = null });
        EditedModel.Use(m => Docs(m)["urlStrategy"] = "localePrefixExceptDefault", info, pageInfo);
        await using var older = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(older, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("promo", "Unlucky promo", "docs"));
        var first = await Entries.CreateAndPublishAsync(older, Entries.Article("first", "Unlucky first", author, root));
        var second = await Entries.CreateAndPublishAsync(older, Entries.Article("second", "Unlucky second", author, root));
        var revisions = await RevisionsAsync(older);
        throws = pages.Throws = true;

        EditedModel.Use(_ => { }, info, pageInfo);
        var error = await RefusesToStartAsync(older);
        Assert.Contains("can't compute 'editorNoteLine', 'memberNoteLine', 'seoLine' of 2 published entries", error, StringComparison.Ordinal);
        Assert.Contains(first, error, StringComparison.Ordinal);
        Assert.Contains(second, error, StringComparison.Ordinal);
        Assert.Contains("'landingPage' can't compute 'headingUpper', 'words' of 1 published entry", error, StringComparison.Ordinal);
        Assert.Contains(root, error, StringComparison.Ordinal);
        Assert.Equal(revisions, await RevisionsAsync(older));

        static JsonObject Docs(JsonObject manifest) => (JsonObject)manifest["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!;
    }
}
