using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Plans;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>Trims the names of authors: a content migration written with the typed plan builder.</summary>
public sealed class TrimAuthorNames() : ContentMigration<Author>("2027-03-trim-author-names")
{
    public override void Migrate(Author current, EntryPlan<Author> plan)
    {
        if (current.Name != current.Name.Trim())
        {
            plan.Set(a => a.Name, current.Name.Trim());
        }
    }
}

/// <summary>Plans (docs/spec/08-agents.md#plans): the typed C# builder, plan documents over HTTP, idempotent seeds and content migrations.</summary>
public sealed class PlanTests
{
    private static readonly Guid Seed = new("4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b30");

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddContentMigration<TrimAuthorNames>());

    private static PlanBuilder SeedPlan(AroniaTestHost host)
    {
        var plan = host.Plan("Seed the main site", Seed);
        var kari = plan.Create("kari", new Author { Name = "Kari Nordmann" });
        var home = plan.Create("home", new LandingPage { Heading = "Home", PublishedOn = new DateOnly(2027, 3, 1) }, site: MainSite.Definition, slug: "home");
        plan.Create("about", new LandingPage
        {
            Heading = "About",
            PublishedOn = new DateOnly(2027, 3, 1),
            Summary = "Who we are",
        }, site: "main", parent: home, slug: "about");
        plan.Update<Author>(kari, a => a.Set(x => x.Bio, "Writes about bikes"));
        return plan.Publish();
    }

    [Fact]
    public async Task A_typed_plan_seeds_content_in_one_changeset_and_applying_it_again_changes_nothing()
    {
        await using var host = await StartAsync();
        var plan = SeedPlan(host);

        var first = await host.ApplyAsync(plan);
        Assert.True(first.Published);
        // The update of an entry the plan creates goes into its create step.
        Assert.Equal(["created", "created", "created"], first.Steps.Select(s => s.Outcome));
        Assert.Equal("Writes about bikes", (string?)(await host.Authoring.GetJson($"entries/{plan.IdOf("kari")}")).Json["fields"]!["bio"]);
        Assert.Equal(plan.IdOf("about"), first.Steps[2].Entry);
        Assert.Equal(plan.IdOf("about").ToString(), await Routes.EntryAtAsync(host, "/about"));
        Assert.Equal("named", await KindAsync(host, first.Changeset!.Value));

        // Again: the same ids, nothing to write, nothing to publish, and no empty changeset left behind.
        var changesets = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets");
        var second = await host.ApplyAsync(SeedPlan(host));
        Assert.All(second.Steps, s => Assert.Equal("unchanged", s.Outcome));
        Assert.False(second.Published);
        Assert.Null(second.Changeset);
        await host.ApplyAsync(SeedPlan(host));
        Assert.Equal(changesets, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));

        // Someone changed the page since: applying the seed repairs it.
        var about = plan.IdOf("about").ToString();
        (await host.Authoring.PatchJson($"entries/{about}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Changed" } })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, about);
        var third = await host.ApplyAsync(SeedPlan(host));
        Assert.Equal("updated", third.Steps[2].Outcome);
        Assert.True(third.Published);
        Assert.Equal("Who we are", (string?)(await Routes.ResolveAsync(host, "/about")).Json["entry"]!["fields"]!["summary"]);
    }

    [Fact]
    public async Task Applying_an_unchanged_plan_again_takes_no_entry_revision()
    {
        await using var host = await StartAsync();
        await host.ApplyAsync(SeedPlan(host));
        // The second apply writes into a fresh changeset, which forks nothing when no step changes anything.
        var revisions = await Database.ScalarAsync(host, "SELECT sum(revision) FROM aronia.entries");
        var entries = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries");

        var again = await host.ApplyAsync(SeedPlan(host));
        Assert.All(again.Steps, s => Assert.Equal("unchanged", s.Outcome));
        await host.ApplyAsync(SeedPlan(host));

        Assert.Equal(entries, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));
        Assert.Equal(revisions, await Database.ScalarAsync(host, "SELECT sum(revision) FROM aronia.entries"));
    }

    [Fact]
    public async Task Steps_on_the_same_entry_see_what_the_steps_before_them_wrote()
    {
        // A plan reads its entries once (PlanEntries): every step after a write must still see that write.
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        static JsonObject Plan(string steps) => (JsonObject)JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Many steps on one entry" }, "steps": [ {{steps}} ], "publish": true }
            """)!;
        async Task<List<string>> ApplyAsync(JsonObject plan)
        {
            var result = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK).Json;
            return [.. result["steps"]!.AsArray().Select(s => (string)s!["outcome"]!)];
        }

        await ApplyAsync(Plan("""
            { "create": "landingPage", "key": "news", "site": "main", "parent": { "path": "/" }, "fields": { "slug": "news", "heading": "News", "publishedOn": "2027-03-01" } },
            { "create": "landingPage", "key": "team", "site": "main", "parent": { "path": "/" }, "fields": { "slug": "team", "heading": "Team", "publishedOn": "2027-03-01" } }
            """));
        var plan = Plan("""
            { "create": "author", "key": "ola", "fields": { "name": "Ola" } },
            { "set": { "$key": "ola" }, "fields": { "name": "Ola" } },
            { "set": { "$key": "ola" }, "fields": { "name": "Ola N." } },
            { "set": { "$key": "ola" }, "fields": { "name": "Ola M." } },
            { "set": { "$key": "ola" }, "fields": { "name": "Ola M." } },
            { "set": { "$key": "team" }, "fields": { "summary": "Who we are" } },
            { "move": { "$key": "team" }, "parent": { "$key": "news" } },
            { "set": { "$key": "team" }, "fields": { "summary": "Who we are" } },
            { "set": { "$key": "team" }, "fields": { "summary": "The people" } },
            { "set": { "$key": "team" }, "fields": { "summary": "The people" } }
            """);

        Assert.Equal(["created", "unchanged", "updated", "updated", "unchanged", "updated", "moved", "unchanged", "updated", "unchanged"], await ApplyAsync((JsonObject)plan.DeepClone()));
        // Applied again into a fresh changeset: the steps that put earlier values back write them, and the steps after them see that.
        Assert.Equal(["updated", "unchanged", "updated", "updated", "unchanged", "updated", "unchanged", "unchanged", "updated", "unchanged"], await ApplyAsync(plan));

        Assert.Equal("Ola M.", (string?)(await host.Authoring.GetJson($"entries/{DeterministicId.Create(Seed, "ola")}")).Json["fields"]!["name"]);
        Assert.Equal("The people", (string?)(await Routes.ResolveAsync(host, "/news/team")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["summary"]);
    }

    [Fact]
    public async Task A_plan_document_over_http_refers_to_its_entries_by_key_and_a_dry_run_writes_nothing()
    {
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        var plan = JsonNode.Parse($$"""
            {
              "version": 1,
              "namespace": "{{Seed}}",
              "changeset": { "title": "Seed the news section" },
              "steps": [
                { "create": "author", "key": "ola", "fields": { "name": "Ola" } },
                { "create": "landingPage", "key": "news", "site": "main", "parent": { "path": "/" },
                  "fields": { "slug": "news", "heading": "News", "publishedOn": "2027-03-01" } },
                { "set": { "$key": "news" }, "fields": { "summary": "What's new" } }
              ],
              "publish": true
            }
            """)!;

        var dry = (await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)dry["dryRun"]!);
        Assert.Equal(3, dry["steps"]!.AsArray().Count);
        Assert.Null(await Routes.EntryAtAsync(host, "/news"));

        var applied = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)applied["published"]!);
        var news = (string)applied["steps"]![1]!["entry"]!;
        Assert.Equal(DeterministicId.Create(Seed, "news").ToString(), news);
        Assert.Equal("What's new", (string?)(await Routes.ResolveAsync(host, "/news")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["summary"]);

        // A failing step names itself, and nothing of the plan stays.
        var broken = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Broken" },
              "steps": [ { "create": "author", "key": "per", "fields": { "name": "Per" } }, { "set": { "$key": "nobody" }, "fields": { "name": "X" } } ] }
            """)!;
        var problem = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = broken })).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        // By the plan's own names: the step's target key, and the key beside any id of the plan in the message.
        Assert.StartsWith("Step 1 (set 'nobody')", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Contains($"nobody ({DeterministicId.Create(Seed, "nobody")})", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", DeterministicId.Create(Seed, "per")));

        // A locale on a step that sets only invariant fields changes them for every locale: the result warns.
        var translated = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Translate" },
              "steps": [ { "set": { "$key": "ola" }, "locale": "nb", "fields": { "name": "Ola N." } },
                         { "set": { "$key": "ola" }, "locale": "nb", "fields": { "bio": "Skriver" } } ] }
            """)!;
        var warned = (await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = translated })).Expect(HttpStatusCode.OK).Json;
        var warning = Assert.Single(warned["warnings"]!.AsArray());
        Assert.Equal("invariantFields", (string?)warning!["code"]);
        Assert.Equal("/steps/0", (string?)warning["path"]);
        Assert.StartsWith("Step 0 (set 'ola'): The locale 'nb' was given, but 'name' is invariant", (string?)warning["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_plan_warns_for_a_field_left_empty_and_not_when_a_later_step_fills_it()
    {
        await using var host = await StartAsync();
        var empty = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Empty" },
              "steps": [ { "create": "author", "key": "ola" } ], "publish": false
            }
            """)!;
        var warned = (await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = empty })).Expect(HttpStatusCode.OK).Json;
        var warning = Assert.Single(warned["warnings"]!.AsArray())!;
        Assert.Equal("requiredMissing", (string?)warning["code"]);
        Assert.Equal("/steps/0/fields/name", (string?)warning["path"]);
        Assert.StartsWith("Step 0 (create 'ola'): 'name' is required to publish", (string?)warning["message"], StringComparison.Ordinal);

        // Written twice, warned once for the last step that wrote it; filled in later, not at all.
        var writtenTwice = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Twice" },
              "steps": [
                { "create": "author", "key": "ola", "fields": { } },
                { "set": { "$key": "ola" }, "fields": { "bio": "Skriver" } }
              ], "publish": false
            }
            """)!;
        var twice = (await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = writtenTwice })).Expect(HttpStatusCode.OK).Json;
        var second = Assert.Single(twice["warnings"]!.AsArray())!;
        Assert.Equal("/steps/1/fields/name", (string?)second["path"]);
        Assert.StartsWith("Step 1 (set 'ola'): 'name' is required to publish", (string?)second["message"], StringComparison.Ordinal);

        var filled = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Filled" },
              "steps": [
                { "create": "author", "key": "ola", "fields": { } },
                { "set": { "$key": "ola" }, "fields": { "name": "Ola" } }
              ], "publish": false
            }
            """)!;
        var done = (await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = filled })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(done["warnings"]!.AsArray());

        // A create whose fields change nothing from the defaults still reports its final state's warnings: a keyed
        // singleton whose key is set but another required field is missing, and a create that only sets a default value.
        var keyed = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Keyed" },
              "steps": [ { "create": "panel", "key": "footer", "site": "main", "fields": { "key": "footer" } } ], "publish": false
            }
            """)!;
        var keyedWarned = (await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = keyed })).Expect(HttpStatusCode.OK).Json;
        var keyedWarning = Assert.Single(keyedWarned["warnings"]!.AsArray())!;
        Assert.Equal("requiredMissing", (string?)keyedWarning["code"]);
        Assert.Equal("/steps/0/fields/heading", (string?)keyedWarning["path"]);
        Assert.StartsWith("Step 0 (create 'footer'): 'heading' is required to publish", (string?)keyedWarning["message"], StringComparison.Ordinal);

        var defaulted = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Defaulted" },
              "steps": [ { "create": "note", "key": "welcome", "fields": { "tagline": "Welcome" } } ], "publish": false
            }
            """)!;
        var defaultWarned = (await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = defaulted })).Expect(HttpStatusCode.OK).Json;
        var defaultWarning = Assert.Single(defaultWarned["warnings"]!.AsArray())!;
        Assert.Equal("requiredMissing", (string?)defaultWarning["code"]);
        Assert.Equal("/steps/0/fields/heading", (string?)defaultWarning["path"]);
        Assert.StartsWith("Step 0 (create 'welcome'): 'heading' is required to publish", (string?)defaultWarning["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_plan_result_carries_at_most_hundred_warnings_and_counts_the_rest()
    {
        await using var host = await StartAsync();
        var steps = string.Join(",", Enumerable.Range(0, 101).Select(i => $$"""{ "create": "author", "key": "a{{i}}", "fields": { } }"""));
        var plan = (JsonObject)JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Many" }, "steps": [ {{steps}} ], "publish": false }
            """)!;
        var warned = (await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK).Json;
        var warnings = warned["warnings"]!.AsArray();
        Assert.Equal(101, warnings.Count);
        Assert.All(warnings.Take(100), w => Assert.Equal("/steps/", ((string?)w!["path"])![..7]));
        Assert.Equal("moreWarnings", (string?)warnings[100]!["code"]);
        Assert.Equal(1, (int?)warnings[100]!["count"]);
    }

    [Fact]
    public async Task A_plan_applied_as_a_run_reports_each_chunk_warnings()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "2", ["Aronia:Plans:ChunkSize"] = "2" });
        var steps = string.Join(",", Enumerable.Range(0, 3).Select(i => $$"""{ "create": "author", "key": "a{{i}}", "fields": { } }"""));
        var plan = (JsonObject)JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Many" }, "steps": [ {{steps}} ], "publish": false }
            """)!;
        var started = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.Accepted).Json;
        Assert.Empty(started["steps"]!.AsArray());
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(TestContext.Current.CancellationToken);
        var run = (await host.Authoring.GetJson($"runs/{started["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)run["state"]);
        Assert.Empty(run["result"]!["steps"]!.AsArray());
        var warnings = run["result"]!["warnings"]!.AsArray();
        Assert.Equal(3, warnings.Count);
        Assert.Equal(new string?[] { "/steps/0/fields/name", "/steps/1/fields/name", "/steps/2/fields/name" }, warnings.Select(w => (string?)w!["path"]));
    }

    [Fact]
    public async Task Step_results_name_their_entry_with_type_key_and_title_in_dry_runs_and_real_calls()
    {
        await using var host = await StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home page", site: "main"));
        var moving = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("moving", "Moving page", site: "main", parent: home));
        var unpublish = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("unpublished", "Unpublished page", site: "main", parent: home));
        var delete = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("old-news", "Old news", site: "main", parent: home));
        var existing = await Entries.CreateAndPublishAsync(host, Entries.Author("Existing author"));
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Named steps" }, "publish": false,
              "steps": [
                { "create": "author", "key": "ola", "fields": { "name": "Ola" } },
                { "set": { "$key": "ola" }, "fields": { "name": "Ola via key" } },
                { "set": "{{DeterministicId.Create(Seed, "ola")}}", "fields": { "name": "Ola final" } },
                { "set": "{{existing}}", "fields": { "name": "Existing renamed" } },
                { "move": "{{moving}}" },
                { "unpublish": "{{unpublish}}" },
                { "delete": "{{delete}}" }
              ] }
            """)!;
        var dry = (await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        var real = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK).Json;

        static List<(string? Type, string? Key, string? Title)> Names(JsonNode result) =>
            [.. result["steps"]!.AsArray().Select(s => ((string?)s!["type"], (string?)s!["key"], (string?)s!["title"]))];

        List<(string? Type, string? Key, string? Title)> expected =
        [
            ("author", "ola", "Ola final"),
            ("author", "ola", "Ola final"),
            ("author", "ola", "Ola final"),
            ("author", null, "Existing renamed"),
            ("landingPage", null, "Moving page"),
            ("landingPage", null, "Unpublished page"),
            ("landingPage", null, "Old news"),
        ];
        Assert.Equal(expected, Names(dry));
        Assert.Equal(expected, Names(real));
        Assert.Equal(["created", "updated", "updated", "updated", "moved", "unpublished", "deleted"], real["steps"]!.AsArray().Select(s => (string?)s!["outcome"]));
    }

    [Fact]
    public async Task A_renamed_entry_shows_its_final_title_on_every_step()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Old title"));
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Rename" },
              "steps": [
                { "set": "{{author}}", "fields": { "name": "Middle title" } },
                { "set": "{{author}}", "fields": { "name": "New title" } }
              ] }
            """)!;
        var applied = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK).Json;
        Assert.All(applied["steps"]!.AsArray(), step =>
        {
            Assert.Equal(("author", (string?)null, "New title"), ((string?)step!["type"], (string?)step["key"], (string?)step["title"]));
        });
    }

    [Fact]
    public async Task An_unchanged_plan_has_titles_and_an_entry_with_only_an_nb_variant_has_one()
    {
        await using var host = await StartAsync();
        await host.ApplyAsync(SeedPlan(host));
        var again = await host.ApplyAsync(SeedPlan(host));
        Assert.All(again.Steps, s => Assert.Equal("unchanged", s.Outcome));
        Assert.Equal(
            [("author", "kari", "Kari Nordmann"), ("landingPage", "home", "Home"), ("landingPage", "about", "About")],
            again.Steps.Select(s => (s.Type, s.Key, s.Title)));

        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "tag", ["locale"] = "nb", ["fields"] = new JsonObject { ["label"] = "Norsk etikett" },
        });
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Norwegian" },
              "steps": [ { "set": "{{tag}}", "locale": "nb", "fields": { "label": "Ny etikett" } } ] }
            """)!;
        var applied = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK).Json;
        var step = Assert.Single(applied["steps"]!.AsArray())!;
        Assert.Equal(("tag", (string?)null, "Ny etikett"), ((string?)step["type"], (string?)step["key"], (string?)step["title"]));
    }

    [Fact]
    public async Task Deleting_a_published_or_never_published_entry_keeps_its_title_when_applied_again_to_the_same_changeset()
    {
        await using var host = await StartAsync();
        var published = await Entries.CreateAndPublishAsync(host, Entries.Author("Published author"));
        var draft = await Entries.CreateAsync(host, Entries.Author("Draft author"));
        var plan = (JsonObject)JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Deletes" },
              "steps": [ { "delete": "{{published}}" }, { "delete": "{{draft}}" } ] }
            """)!;
        var first = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        static List<(string? Type, string? Title)> Names(JsonNode result) =>
            [.. result["steps"]!.AsArray().Select(s => ((string?)s!["type"], (string?)s!["title"]))];
        Assert.Equal([("author", "Published author"), ("author", "Draft author")], Names(first));

        plan["changeset"]!["id"] = (string)first["changeset"]!;
        var again = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([("author", "Published author"), ("author", "Draft author")], Names(again));
    }

    [Fact]
    public async Task A_step_may_refer_to_an_entry_a_later_step_creates_and_pages_are_placed_in_step_order()
    {
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        // The parent links to its children (a cycle through the tree), and the keys' ids sort in another order than the steps.
        var plan = JsonNode.Parse($$"""
            {
              "version": 1,
              "namespace": "{{Seed}}",
              "changeset": { "title": "Docs" },
              "steps": [
                { "create": "landingPage", "key": "docs", "site": "main", "parent": { "path": "/" },
                  "fields": { "slug": "docs", "heading": "Docs", "publishedOn": "2027-03-01",
                              "links": [ { "key": "l1", "fields": { "label": "Start", "target": { "kind": "internal", "ref": { "$key": "start" } } } } ] } },
                { "create": "landingPage", "key": "zeta", "site": "main", "parent": { "$key": "docs" }, "fields": { "slug": "zeta", "heading": "Zeta", "publishedOn": "2027-03-01" } },
                { "create": "landingPage", "key": "start", "site": "main", "parent": { "$key": "docs" }, "fields": { "slug": "start", "heading": "Start", "publishedOn": "2027-03-01" } },
                { "create": "landingPage", "key": "alpha", "site": "main", "parent": { "$key": "docs" }, "fields": { "slug": "alpha", "heading": "Alpha", "publishedOn": "2027-03-01" } }
              ],
              "publish": true
            }
            """)!;
        var applied = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)applied["published"]!);
        Assert.All(applied["steps"]!.AsArray(), s => Assert.Equal("created", (string?)s!["outcome"]));
        Assert.Equal(["zeta", "start", "alpha"], await ChildSlugsAsync(host, "/docs"));
        Assert.Equal("/docs/start", (string?)(await Routes.ResolveAsync(host, "/docs")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["links"]![0]!["fields"]!["target"]!["url"]);

        // Applied again, nothing changes: every page is where its step puts it.
        var again = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        Assert.All(again["steps"]!.AsArray(), s => Assert.Equal("unchanged", (string?)s!["outcome"]));
        Assert.Null(again["changeset"]);

        // A create step takes after or before (a placed sibling, or one the changeset put somewhere), and so does a move
        // step; an existing page's create step with after moves it. Applied again, nothing changes.
        var reorder = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Reorder" }, "publish": true,
              "steps": [ { "move": { "$key": "alpha" }, "parent": { "$key": "docs" }, "before": { "$key": "start" } },
                         { "create": "landingPage", "key": "first", "site": "main", "parent": { "$key": "docs" }, "before": { "$key": "alpha" },
                           "fields": { "slug": "first", "heading": "First", "publishedOn": "2027-03-01" } },
                         { "create": "landingPage", "key": "zeta", "site": "main", "parent": { "$key": "docs" }, "after": { "$key": "start" } } ] }
            """)!;
        var reordered = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = reorder.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["moved", "created", "moved"], reordered["steps"]!.AsArray().Select(s => (string?)s!["outcome"]));
        Assert.Equal(["first", "alpha", "start", "zeta"], await ChildSlugsAsync(host, "/docs"));
        var reapplied = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = reorder })).Expect(HttpStatusCode.OK).Json;
        Assert.All(reapplied["steps"]!.AsArray(), s => Assert.Equal("unchanged", (string?)s!["outcome"]));
    }

    [Fact]
    public async Task A_create_step_with_a_key_and_an_id_gives_the_key_on_later_steps()
    {
        await using var host = await StartAsync();
        var id = Guid.CreateVersion7();
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Keyed id" },
              "steps": [
                { "create": "author", "key": "guide", "id": "{{id}}", "fields": { "name": "A" } },
                { "set": "{{id}}", "fields": { "name": "B" } }
              ] }
            """)!;
        var applied = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK).Json;
        Assert.All(applied["steps"]!.AsArray(), step =>
        {
            Assert.Equal(("author", "guide", "B"), ((string?)step!["type"], (string?)step["key"], (string?)step["title"]));
        });
    }

    [Fact]
    public async Task A_create_step_with_a_key_and_an_id_writes_that_id_and_the_key_names_it()
    {
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        // An entry made elsewhere (its id isn't the key's UUIDv5), kept in a seed under a key: $key names its id.
        var made = Guid.CreateVersion7();
        JsonNode Plan(Guid other) => JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Seed}}", "changeset": { "title": "Keyed" }, "publish": true,
              "steps": [
                { "create": "landingPage", "key": "guide", "id": "{{made}}", "site": "main", "parent": { "path": "/" },
                  "fields": { "slug": "guide", "heading": "Guide", "publishedOn": "2027-03-01" } },
                { "create": "landingPage", "key": "child", "site": "main", "parent": { "$key": "guide" },
                  "fields": { "slug": "child", "heading": "Child", "publishedOn": "2027-03-01",
                              "links": [ { "key": "l1", "fields": { "label": "Up", "target": { "kind": "internal", "ref": { "$key": "guide" } } } } ] } },
                { "create": "landingPage", "key": "guide", "id": "{{other}}", "mode": "update" }
              ] }
            """)!;
        // One key with two ids is refused.
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = Plan(Guid.CreateVersion7()) })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var plan = Plan(made);
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK);
        var child = (await Routes.ResolveAsync(host, "/guide/child")).Expect(HttpStatusCode.OK).Json["entry"]!;
        Assert.Equal(made.ToString(), (string?)child["sys"]!["parent"]);
        Assert.Equal(made.ToString(), (string?)child["fields"]!["links"]![0]!["fields"]!["target"]!["ref"]!["id"]);
        var again = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK).Json;
        Assert.All(again["steps"]!.AsArray(), s => Assert.Equal("unchanged", (string?)s!["outcome"]));
    }

    [Fact]
    public async Task Pages_created_one_by_one_in_a_changeset_publish_in_the_order_they_were_created()
    {
        await using var host = await StartAsync();
        var home = await Routes.PageAsync(host, "home");
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Section" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var slugs = new[] { "c", "a", "d", "b" };
        foreach (var slug in slugs)
        {
            (await host.Authoring.PostJson("entries", new JsonObject
            {
                ["type"] = "landingPage", ["site"] = "main", ["parent"] = home, ["changeset"] = changeset,
                ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = slug.ToUpperInvariant(), ["publishedOn"] = "2027-03-01" },
            })).Expect(HttpStatusCode.Created);
        }
        (await host.Authoring.PostJson($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal(slugs, await ChildSlugsAsync(host, "/"));

        // Created in the shared draft at a position, a page keeps it as its draft sort key and takes it when published.
        var e = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["parent"] = home, ["after"] = (await Routes.EntryAtAsync(host, "/a"))!, ["target"] = "shared",
            ["fields"] = new JsonObject { ["slug"] = "e", ["heading"] = "E", ["publishedOn"] = "2027-03-01" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{e}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal(["c", "a", "e", "d", "b"], await ChildSlugsAsync(host, "/"));
    }

    private static async Task<List<string>> ChildSlugsAsync(AroniaTestHost host, string path)
    {
        var parent = await Routes.EntryAtAsync(host, path);
        var tree = (await host.Query.GetJson($"sites/main/tree?root={parent}&depth=1&select=slug")).Expect(HttpStatusCode.OK).Json;
        return [.. tree["items"]!.AsArray().Skip(1).Select(c => (string)c!["fields"]!["slug"]!)];
    }

    [Fact]
    public async Task A_content_migration_writes_a_migration_changeset_published_as_one_step_and_runs_once()
    {
        await using var host = await StartAsync();
        var spaced = await Entries.CreateAndPublishAsync(host, Entries.Author("  Kari  "));
        var tidy = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        var tidyVersions = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid", tidy);

        var dry = (await host.Authoring.PostJson("migrations/2027-03-trim-author-names/run?dryRun=true", new JsonObject { ["publish"] = true })).Expect(HttpStatusCode.OK).Json;
        var step = Assert.Single(dry["steps"]!.AsArray())!;
        Assert.Equal(spaced, (string?)step["entry"]);
        Assert.Equal(("author", (string?)null, "Kari"), ((string?)step["type"], (string?)step["key"], (string?)step["title"]));
        Assert.Equal("  Kari  ", (string?)(await host.Authoring.GetJson($"entries/{spaced}")).Json["fields"]!["name"]);

        var run = (await host.Authoring.PostJson("migrations/2027-03-trim-author-names/run", new JsonObject { ["publish"] = true })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)run["published"]!);
        var runStep = Assert.Single(run["steps"]!.AsArray())!;
        Assert.Equal(("author", (string?)null, "Kari"), ((string?)runStep["type"], (string?)runStep["key"], (string?)runStep["title"]));
        Assert.Equal("migration", await KindAsync(host, Guid.Parse((string)run["changeset"]!)));
        Assert.Equal("Kari", (string?)(await host.Authoring.GetJson($"entries/{spaced}")).Json["fields"]!["name"]);
        Assert.Equal(tidyVersions, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid", tidy));

        var again = (await host.Authoring.PostJson("migrations/2027-03-trim-author-names/run", new JsonObject { ["publish"] = true })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)again["alreadyApplied"]!);
        (await host.Authoring.PostJson("migrations/nope/run", new JsonObject())).Problem(HttpStatusCode.NotFound, "not_found", "migration");
    }

    private static async Task<string> KindAsync(AroniaTestHost host, Guid changeset)
    {
        return (await Database.ScalarTextAsync(host, "SELECT kind FROM aronia.changesets WHERE id = $1", changeset))!;
    }
}
