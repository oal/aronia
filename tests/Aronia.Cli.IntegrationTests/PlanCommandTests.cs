using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.Cli.IntegrationTests;

/// <summary>Plans from the CLI (docs/spec/08-agents.md#plans): the sample seed, export and apply, file references, reset.</summary>
public sealed class PlanCommandTests
{
    [Fact]
    public async Task The_sample_seed_plan_seeds_the_site_and_applying_it_again_changes_nothing()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        var first = (await cli.RunAsync("seed")).Ok();
        Assert.True((bool)first.Data!["published"]!);
        Assert.Contains(first.Data["steps"]!.AsArray(), s => (string?)s!["outcome"] == "created");

        async Task<JsonNode> Resolve(string path) => JsonNode.Parse(await host.Query.GetStringAsync($"sites/main/resolve?path={Uri.EscapeDataString(path)}", TestContext.Current.CancellationToken))!;
        Assert.Equal("Layering for autumn hikes", (string?)(await Resolve("/journal/2026/layering-for-autumn-hikes"))["entry"]!["fields"]!["heading"]);
        Assert.Equal("Lag på lag for høstturer", (string?)(await Resolve("/nb/journalen/2026/lag-pa-lag-for-hostturer"))["entry"]!["fields"]!["heading"]);
        var about = (await Resolve("/about"))["entry"]!["fields"]!["body"]!;
        Assert.Equal("Made for long days outside", (string?)about["content"]![0]!["content"]![0]!["text"]);
        var ridge = (await Resolve("/journal/2026/a-long-day-on-the-ridge"))["entry"]!;
        Assert.Equal("Tor Eide", (string?)ridge["fields"]!["author"]!["sys"]!["title"]);
        // A Markdown directive in @texts became the body's quote component.
        Assert.Contains(ridge["fields"]!["body"]!["content"]!.AsArray(), n => (string?)n!["attrs"]?["componentType"] == "quote");
        // The seed's internal links are key links (aronia:$key): internal links to the entries, which follow their URLs.
        Assert.Contains("\"url\":\"/journal/2026/layering-for-autumn-hikes\",\"locale\":\"en\"}},\"kind\":\"internal\"", ridge["fields"]!["body"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains("\"url\":\"/nb/om-oss/verkstedet\"", (await Resolve("/nb/om-oss"))["entry"]!["fields"]!["body"]!.ToJsonString(), StringComparison.Ordinal);

        // The menus are the built-in Menu type, a singleton per key, with labels per locale; the footer's nest.
        async Task<IEnumerable<string?>> Labels(string key, string locale) =>
            JsonNode.Parse(await host.Query.GetStringAsync($"sites/main/singletons/menu?key={key}&locale={locale}", TestContext.Current.CancellationToken))!["fields"]!["items"]!
                .AsArray().Select(m => (string?)m!["fields"]!["label"]);
        Assert.Equal(["Journal", "About", "Contact", "Help"], await Labels("main", "en"));
        Assert.Equal(["Journalen", "Om oss", "Kontakt", "Hjelp"], await Labels("main", "nb"));
        Assert.Equal(["Halvard", "Read", "Help"], await Labels("footer", "en"));
        Assert.Equal(["Halvard", "Les", "Hjelp"], await Labels("footer", "nb"));

        // About has two pages below it, in the seed's order, in the tree.
        var tree = JsonNode.Parse(await host.Query.GetStringAsync($"sites/main/tree?root={(string?)(await Resolve("/about"))["entry"]!["id"]}&depth=1&locale=nb", TestContext.Current.CancellationToken))!;
        Assert.Equal(["/nb/om-oss", "/nb/om-oss/verkstedet", "/nb/om-oss/jobb"], tree["items"]!.AsArray().Select(i => (string?)i!["sys"]!["url"]));

        // The old site's addresses redirect: an exact path per locale, and a prefix that keeps the rest of the path.
        var old = await Resolve("/nb/om-halvard");
        Assert.Equal(("redirect", "/nb/om-oss", 301), ((string?)old["kind"], (string?)old["location"], (int?)old["status"]));
        var blog = await Resolve("/blog/2026/a-long-day-on-the-ridge");
        Assert.Equal(("/journal/2026/a-long-day-on-the-ridge", 308), ((string?)blog["location"], (int?)blog["status"]));

        // Idempotent: every step finds its entry by id and changes nothing, and an empty changeset isn't published.
        var second = (await cli.RunAsync("seed")).Ok();
        Assert.All(second.Data!["steps"]!.AsArray(), s => Assert.Equal("unchanged", (string?)s!["outcome"]));
        Assert.False((bool)second.Data["published"]!);
    }

    [Fact]
    public async Task Seed_if_empty_applies_to_an_empty_database_and_skips_one_with_content_keeping_edits()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();

        var first = (await cli.RunAsync("seed", "--if-empty", "--json")).Ok();
        Assert.True((bool)first.Data!["published"]!);
        Assert.Empty(first.Data!["skipped"]!.AsArray());

        async Task<string?> HeadingAsync()
        {
            var resolved = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/", TestContext.Current.CancellationToken))!;
            return (string?)resolved["entry"]!["fields"]!["heading"];
        }
        Assert.Equal("Halvard Outdoor", await HeadingAsync());

        // Edit a seeded entry: a restart's seed leaves the edit alone.
        var root = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/", TestContext.Current.CancellationToken))!;
        var rootId = Guid.Parse((string)root["entry"]!["id"]!);
        await host.ExecuteAsync(new Operations.Entries.UpdateEntry
        {
            Entry = new Aronia.Content.EntryRef(rootId), Target = "shared", Set = new JsonObject { ["heading"] = "Edited locally" },
        });
        await host.PublishAsync(rootId);

        var skipped = (await cli.RunAsync("seed", "--if-empty", "--json")).Ok();
        Assert.False((bool)skipped.Data!["seeded"]!);
        Assert.Equal("hasEntries", (string?)skipped.Data!["reason"]);
        Assert.Equal(["reason", "seeded"], skipped.Data!.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal));
        Assert.Equal("Edited locally", await HeadingAsync());

        // On a terminal the skip names the command that applies the plan, in this invocation's name.
        cli.Variables["ARONIA_COMMAND"] = "npx aronia-cms";
        var text = (await cli.RunAsync("seed", "--if-empty", "--text")).Ok();
        Assert.Contains("Seed skipped", text.Out, StringComparison.Ordinal);
        Assert.Contains("npx aronia-cms seed", text.Out, StringComparison.Ordinal);

        // Without --if-empty the seed still applies to a database with content and repairs the drift.
        var repaired = (await cli.RunAsync("seed", "--json")).Ok();
        Assert.Empty(repaired.Data!["skipped"]!.AsArray());
        Assert.Contains(repaired.Data!["steps"]!.AsArray(), s => (string?)s!["outcome"] == "updated");
        Assert.Equal("Halvard Outdoor", await HeadingAsync());
    }

    [Fact]
    public async Task Seed_if_empty_counts_deleted_entries_as_filling_the_database()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        var author = (await host.ExecuteAsync(new Operations.Entries.CreateEntry
        {
            Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Gone" },
        })).Entry.Id;
        await host.ExecuteAsync(new Operations.Entries.DeleteEntry { Entry = new Aronia.Content.EntryRef(author) });

        var skipped = (await cli.RunAsync("seed", "--if-empty", "--json")).Ok();
        Assert.False((bool)skipped.Data!["seeded"]!);
        Assert.Equal("hasEntries", (string?)skipped.Data!["reason"]);
        Assert.Equal(["reason", "seeded"], skipped.Data!.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("older")]
    [InlineData("unreachable")]
    public async Task Seed_if_empty_fails_without_seeding_when_the_question_itself_fails(string failure)
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        cli.WrapHandler = failure == "older"
            ? HostFailures.WithoutOperation("system.hasEntries")
            : HostFailures.Unreachable("/system/has-entries");

        var refused = await cli.RunAsync("seed", "--if-empty", "--json");

        Assert.NotEqual(0, refused.Exit);
        Assert.False((await host.ExecuteAsync(new Operations.HasEntries())).HasEntries);
    }

    [Fact]
    public async Task Seed_if_empty_fails_without_seeding_when_the_caller_cannot_ask()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        cli.WrapHandler = HostFailures.Refusing("/system/has-entries", HttpStatusCode.Forbidden, "refused", "missingPermission",
            "The actor may not ask whether the database has entries.");

        var refused = await cli.RunAsync("seed", "--if-empty", "--json");

        Assert.Equal(3, refused.Exit);
        Assert.Contains("may not ask whether the database has entries", (string?)refused.Problem["message"], StringComparison.Ordinal);
        Assert.False((await host.ExecuteAsync(new Operations.HasEntries())).HasEntries);
    }

    [Fact]
    public async Task Seed_if_empty_fails_without_seeding_when_the_answer_is_malformed()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        cli.WrapHandler = HostFailures.Answering("/system/has-entries", """{ "entries": 0, "empty": true }""");

        var refused = await cli.RunAsync("seed", "--if-empty", "--json");

        Assert.NotEqual(0, refused.Exit);
        Assert.Equal("badResponse", (string?)refused.Problem["reason"]);
        Assert.False((await host.ExecuteAsync(new Operations.HasEntries())).HasEntries);
    }

    [Fact]
    public async Task A_plan_publishes_a_slug_with_an_underscore_and_repeated_hyphens()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        var plan = Path.Combine(cli.Home, "slugs.json");
        File.WriteAllText(plan, new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = "6f1d2c3b-4a5e-4f70-8a9b-0c1d2e3f4a5c",
            ["changeset"] = new JsonObject { ["title"] = "Slugs" },
            ["publish"] = true,
            ["steps"] = new JsonArray(
                new JsonObject { ["create"] = "landingPage", ["key"] = "home", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Home" } },
                new JsonObject
                {
                    ["create"] = "landingPage", ["key"] = "reports", ["site"] = "main", ["parent"] = new JsonObject { ["$key"] = "home" },
                    ["fields"] = new JsonObject { ["slug"] = "reports_2023--q4", ["heading"] = "Reports" },
                }),
        }.ToJsonString());
        (await cli.RunAsync("apply", plan)).Ok();
        var resolved = JsonNode.Parse(await host.Query.GetStringAsync($"sites/main/resolve?path={Uri.EscapeDataString("/reports_2023--q4")}", TestContext.Current.CancellationToken))!;
        Assert.Equal("Reports", (string?)resolved["entry"]!["fields"]!["heading"]);
    }

    [Fact]
    public async Task On_a_terminal_a_seed_that_changes_nothing_asks_nothing_and_runs_once()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        cli.Interactive = true;
        cli.Input = "y\n";
        var first = (await cli.RunAsync("seed")).Ok();
        Assert.Contains("Go ahead? [y/N]", first.Error, StringComparison.Ordinal);
        Assert.Contains("published", first.Out, StringComparison.Ordinal);

        // Nothing drifted: the dry run is the answer, with no question and no second run.
        var changesets = await host.ExecuteAsync(new Operations.Changesets.ListChangesets { Limit = 100 });
        cli.Input = "";
        cli.Requests.Clear();
        var again = (await cli.RunAsync("seed")).Ok();
        // One call: the dry run.
        Assert.Equal(["POST /api/authoring/v1/plans/apply (dry run)"], cli.Requests.Where(r => r.Contains("plans/apply", StringComparison.Ordinal)));
        Assert.DoesNotContain("Go ahead?", again.Error, StringComparison.Ordinal);
        Assert.Contains("plans.apply: nothing to change.", again.Error, StringComparison.Ordinal);
        Assert.Contains("changeset (none)", again.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("dry run", again.Out + again.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(changesets.Items.Count, (await host.ExecuteAsync(new Operations.Changesets.ListChangesets { Limit = 100 })).Items.Count);
    }

    [Fact]
    public async Task A_plan_file_with_a_key_a_step_does_not_take_is_refused_with_the_key_named()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        var plan = Path.Combine(cli.Home, "plan.yaml");
        File.WriteAllText(plan, "version: 1\nnamespace: 6f1d2c3b-4a5e-4f70-8a9b-0c1d2e3f4a5b\nchangeset:\n  title: Authors\nsteps:\n  - create: author\n    key: kari\n    field:\n      name: Kari Nordmann\n");
        var refused = await cli.RunAsync("apply", plan);
        Assert.Equal(("usage", "badInput"), ((string?)refused.Problem["code"], (string?)refused.Problem["reason"]));
        Assert.Contains("/plan/steps/0/field 'field' isn't a property here (properties: create, set,", refused.Problem.ToJsonString(Aronia.Json.AroniaJson.Options), StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_publish_keeps_the_seed_plans_changeset_open_where_publishing_needs_an_approval()
    {
        // #4 of the v1 stress tests' open findings: a plan with publish: true can't run where publishing needs a person's
        // approval, and the CLI had no way to apply it without editing the plan.
        await using var host = await SampleHost.StartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        var refused = await cli.RunAsync("seed");
        Assert.NotEqual(0, refused.Exit);
        Assert.Equal("approvalRequired", (string?)refused.Problem["reason"]);
        Assert.Contains("--no-publish", (string?)refused.Problem["hint"], StringComparison.Ordinal);

        var seeded = (await cli.RunAsync("seed", "--no-publish")).Ok();
        Assert.False((bool)seeded.Data!["published"]!);
        var changeset = (string)seeded.Data["changeset"]!;
        Assert.Equal("open", (string?)(await cli.RunAsync("op", "changesets.get", $"changeset={changeset}")).Ok().Data!["state"]);

        // apply takes it too, for any plan file.
        var plan = Path.Combine(cli.Home, "plan.yaml");
        File.WriteAllText(plan, "version: 1\nnamespace: 6f1d2c3b-4a5e-4f70-8a9b-0c1d2e3f4a5b\nchangeset:\n  title: Authors\npublish: true\nsteps:\n  - create: author\n    key: kari\n    fields:\n      name: Kari Nordmann\n");
        var applied = (await cli.RunAsync("apply", plan, "--no-publish")).Ok();
        Assert.False((bool)applied.Data!["published"]!);
        Assert.NotEqual(changeset, (string?)applied.Data["changeset"]);
    }

    [Fact]
    public async Task Apply_and_seed_name_the_changeset_with_title_and_description()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        async Task<JsonNode> ChangesetOfAsync(CliRun applied) =>
            (await cli.RunAsync("op", "changesets.get", $"changeset={applied.Ok().Data!["changeset"]}")).Ok().Data!;

        var seeded = await ChangesetOfAsync(await cli.RunAsync("seed", "--no-publish", "--title", "New help pages", "--description", "Shipping and returns"));
        Assert.Equal("New help pages", (string?)seeded["title"]);
        Assert.Equal("Shipping and returns", (string?)seeded["description"]);

        const string Steps = "publish: false\nsteps:\n  - create: author\n    key: kari\n    fields:\n      name: Kari Nordmann\n";
        var named = Path.Combine(cli.Home, "named.yaml");
        File.WriteAllText(named, "version: 1\nnamespace: 6f1d2c3b-4a5e-4f70-8a9b-0c1d2e3f4a5b\nchangeset:\n  title: Authors\n  description: Who writes\n" + Steps);
        var applied = await ChangesetOfAsync(await cli.RunAsync("apply", named, "--title", "Add Kari"));
        Assert.Equal("Add Kari", (string?)applied["title"]);
        Assert.Equal("Who writes", (string?)applied["description"]);

        // A plan needn't name a changeset itself.
        var unnamed = Path.Combine(cli.Home, "unnamed.yaml");
        File.WriteAllText(unnamed, "version: 1\nnamespace: 7a2e3d4c-5b6f-4081-9bac-1d2e3f4a5b6c\n" + Steps);
        Assert.Equal("Add Kari again", (string?)(await ChangesetOfAsync(await cli.RunAsync("apply", unnamed, "--title", "Add Kari again")))["title"]);

        // An empty title (an unset shell variable, say) is refused, by the check too.
        var empty = await cli.RunAsync("apply", named, "--title", " ");
        Assert.NotEqual(0, empty.Exit);
        Assert.Contains("'title' can't be empty", empty.Problem.ToJsonString(System.Text.Json.JsonSerializerOptions.Default).Replace("\\u0027", "'", StringComparison.Ordinal), StringComparison.Ordinal);
        var check = await cli.RunAsync("apply", named, "--title", "", "--check");
        Assert.Contains(check.Data!["problems"]!.AsArray(), p => (string?)p!["path"] == "/changeset/title");

        // An open changeset the plan names keeps its own title.
        var open = (string)applied["id"]!;
        var resumed = Path.Combine(cli.Home, "resumed.yaml");
        File.WriteAllText(resumed, $"version: 1\nnamespace: 6f1d2c3b-4a5e-4f70-8a9b-0c1d2e3f4a5b\nchangeset:\n  id: {open}\n  title: Authors\n" + Steps.Replace("Kari Nordmann", "Kari N.", StringComparison.Ordinal));
        var kept = await ChangesetOfAsync(await cli.RunAsync("apply", resumed, "--title", "Rename Kari"));
        Assert.Equal(open, (string?)kept["id"]);
        Assert.Equal("Add Kari", (string?)kept["title"]);
    }

    [Fact]
    public async Task The_dry_run_of_a_publishing_plan_too_large_to_dry_run_warns_in_text_and_json()
    {
        await using var host = await SampleHost.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "2" });
        using var cli = new CliSession(host, agent: true);
        await cli.LoginAsync(agent: true);
        var plan = Path.Combine(cli.Home, "plan.yaml");
        File.WriteAllText(plan, "version: 1\nnamespace: 0d6c2b1a-3e4f-4a5b-8c7d-9e0f1a2b3c4d\nchangeset:\n  title: Authors\npublish: true\nsteps:\n" +
            string.Concat(Enumerable.Range(0, 5).Select(i => $"  - create: author\n    key: a{i}\n    fields:\n      name: Author {i}\n")));

        var json = (await cli.RunAsync("apply", plan, "--dry-run", "--json")).Ok();
        var warning = Assert.Single(json.Envelope["meta"]!["warnings"]!.AsArray(), w => (string?)w!["code"] == "notDryRun")!;
        Assert.Equal(5, (int?)warning["count"]);
        Assert.Contains("changesets.validate", (string?)warning["message"], StringComparison.Ordinal);
        Assert.Contains("--check", (string?)warning["message"], StringComparison.Ordinal);
        Assert.NotNull((string?)json.Envelope["meta"]!["confirmToken"]);

        var text = (await cli.RunAsync("apply", plan, "--dry-run", "--text")).Ok();
        Assert.Contains("nothing applied: the plan's 5 steps are too many to dry-run", text.Out, StringComparison.Ordinal);
        Assert.Contains("warning: The plan has 5 steps, more than the dry-run limit (3)", text.Error, StringComparison.Ordinal);

        // Without --dry-run the CLI runs the dry run itself and stops for confirmation: the warning comes with the problem.
        var unconfirmed = await cli.RunAsync("apply", plan, "--json");
        Assert.Equal("confirmTokenRequired", (string?)unconfirmed.Problem["reason"]);
        Assert.Contains(unconfirmed.Envelope["meta"]!["warnings"]!.AsArray(), w => (string?)w!["code"] == "notDryRun");
        var unconfirmedText = await cli.RunAsync("apply", plan, "--text");
        Assert.NotEqual(0, unconfirmedText.Exit);
        Assert.Contains("warning: The plan has 5 steps", unconfirmedText.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Apply_dry_run_text_names_the_entries_its_steps_change()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        var deleted = (await host.ExecuteAsync(new Operations.Entries.CreateEntry
        {
            Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Old\nnews" },
        })).Entry.Id;

        var plan = Path.Combine(cli.Home, "named.yaml");
        const string Namespace = "0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c9a";
        File.WriteAllText(plan, $$"""
            version: 1
            namespace: {{Namespace}}
            changeset: { title: Named steps }
            publish: false
            steps:
              - create: author
                key: new-author
                fields:
                  name: New author
              - delete: {{deleted}}
            """);

        var text = (await cli.RunAsync("apply", plan, "--dry-run", "--text")).Ok();
        var newId = Aronia.Plans.DeterministicId.Create(Guid.Parse(Namespace), "new-author");
        Assert.Contains($"create author 'New author' (new-author) {newId} created", text.Out, StringComparison.Ordinal);
        Assert.Contains($"delete author 'Old news' {deleted} deleted", text.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("Old\nnews", text.Out, StringComparison.Ordinal);

        var json = (await cli.RunAsync("apply", plan, "--dry-run", "--json")).Ok();
        var steps = json.Data!["steps"]!.AsArray();
        Assert.Equal(("author", "new-author", "New author"), ((string?)steps[0]!["type"], (string?)steps[0]!["key"], (string?)steps[0]!["title"]));
        Assert.Equal(("author", (string?)null, "Old\nnews"), ((string?)steps[1]!["type"], (string?)steps[1]!["key"], (string?)steps[1]!["title"]));
    }

    [Fact]
    public async Task Apply_dry_run_text_cuts_long_titles_and_escapes_control_characters()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        const string Namespace = "0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c9b";
        var emoji = new string('a', 78) + "😀" + "tail";
        var control = "Bad\u001b[31m\u202e\nTitle";
        var plan = new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Namespace,
            ["changeset"] = new JsonObject { ["title"] = "Titles" },
            ["publish"] = false,
            ["steps"] = new JsonArray(
                new JsonObject { ["create"] = "author", ["key"] = "long", ["fields"] = new JsonObject { ["name"] = new string('x', 100) } },
                new JsonObject { ["create"] = "author", ["key"] = "emoji", ["fields"] = new JsonObject { ["name"] = emoji } },
                new JsonObject { ["create"] = "author", ["key"] = "control", ["fields"] = new JsonObject { ["name"] = control } }),
        };
        var file = Path.Combine(cli.Home, "titles.json");
        File.WriteAllText(file, plan.ToJsonString());

        var text = (await cli.RunAsync("apply", file, "--dry-run", "--text")).Ok();
        var lines = text.Out.Split('\n');
        var ns = Guid.Parse(Namespace);
        const string escaped = @"Bad\u001b[31m\u202e Title";
        Assert.Contains($"  0: create author '{new string('x', 79)}…' (long) {Aronia.Plans.DeterministicId.Create(ns, "long")} created", lines);
        Assert.Contains($"  1: create author '{new string('a', 78)}…' (emoji) {Aronia.Plans.DeterministicId.Create(ns, "emoji")} created", lines);
        Assert.Contains($"  2: create author '{escaped}' (control) {Aronia.Plans.DeterministicId.Create(ns, "control")} created", lines);
        Assert.DoesNotContain("\u001b", text.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202e", text.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Apply_dry_run_text_lists_only_changed_steps()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        var same = (await host.ExecuteAsync(new Operations.Entries.CreateEntry
        {
            Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Same author" },
        })).Entry.Id;
        await host.PublishAsync(same);
        var changed = (await host.ExecuteAsync(new Operations.Entries.CreateEntry
        {
            Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Before" },
        })).Entry.Id;
        await host.PublishAsync(changed);
        var plan = new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = "0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c9c",
            ["changeset"] = new JsonObject { ["title"] = "Mixed" },
            ["publish"] = false,
            ["steps"] = new JsonArray(
                new JsonObject { ["set"] = same.ToString(), ["fields"] = new JsonObject { ["name"] = "Same author" } },
                new JsonObject { ["set"] = changed.ToString(), ["fields"] = new JsonObject { ["name"] = "Changed" } }),
        };
        var file = Path.Combine(cli.Home, "mixed.json");
        File.WriteAllText(file, plan.ToJsonString());

        var text = (await cli.RunAsync("apply", file, "--dry-run", "--text")).Ok();
        var lines = text.Out.Split('\n');
        Assert.Contains("1 unchanged, 1 updated", text.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(lines, line => line.StartsWith("  0: ", StringComparison.Ordinal));
        Assert.Contains($"  1: set author 'Changed' {changed} updated", lines);
    }

    [Fact]
    public async Task Apply_dry_run_text_handles_an_older_host_without_type_key_or_title()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        cli.WrapHandler = inner => new OlderPlanHostHandler(inner);
        const string Namespace = "0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c9d";
        var plan = new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Namespace,
            ["changeset"] = new JsonObject { ["title"] = "Older host" },
            ["publish"] = false,
            ["steps"] = new JsonArray(new JsonObject { ["create"] = "author", ["key"] = "old", ["fields"] = new JsonObject { ["name"] = "Old host title" } }),
        };
        var file = Path.Combine(cli.Home, "older.json");
        File.WriteAllText(file, plan.ToJsonString());

        var text = (await cli.RunAsync("apply", file, "--dry-run", "--text")).Ok();
        var id = Aronia.Plans.DeterministicId.Create(Guid.Parse(Namespace), "old");
        Assert.Contains($"  0: create {id} created", text.Out.Split('\n'));
        Assert.DoesNotContain("Old host title", text.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("(old)", text.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("author", text.Out, StringComparison.Ordinal);
    }

    private sealed class OlderPlanHostHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (request.Method != HttpMethod.Post || request.RequestUri?.AbsolutePath.EndsWith("/plans/apply", StringComparison.Ordinal) != true)
            {
                return response;
            }
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (JsonNode.Parse(body) is not JsonObject answer || answer["steps"] is not JsonArray steps)
            {
                return response;
            }
            foreach (var step in steps.OfType<JsonObject>())
            {
                step.Remove("type");
                step.Remove("key");
                step.Remove("title");
            }
            var status = response.StatusCode;
            response.Dispose();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(answer.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public async Task Export_writes_a_plan_that_recreates_the_content_in_another_environment()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        using var from = new CliSession(source, Repo.PathOf("samples"));
        await from.LoginAsync();
        (await from.RunAsync("seed")).Ok();
        var article = (string)(await from.RunAsync("find", "article", "--q", "Layering for autumn hikes")).Ok().Data!["items"]![0]!["id"]!;
        var folder = Path.Combine(from.Home, "export");
        // The article with what it references (its author and tags, its lead image, the page its banner links to, the
        // pages that page's text links to (the workshop, careers and the journal) and their parents), each with its nb
        // variant...
        var closure = (await from.RunAsync("export", article, "--with-refs", "-o", Path.Combine(from.Home, "closure"))).Ok();
        Assert.Equal(17, (int)closure.Data!["steps"]!);
        // ...the image's file beside the plan, named with $blob...
        Assert.Single(Directory.GetFiles(Path.Combine(from.Home, "closure", "files"), "*-autumn-fjord.jpg"));
        Assert.Contains("$blob: \"@files/", File.ReadAllText(Path.Combine(from.Home, "closure", "plan.yaml")), StringComparison.Ordinal);
        Assert.DoesNotContain("publishedAt:", File.ReadAllText(Path.Combine(from.Home, "closure", "plan.yaml")), StringComparison.Ordinal);
        // ...and the whole site, which a fresh environment can publish (articles need their mount page and the settings),
        // with the times its entries were first published (--published-at), which the copy keeps.
        var exported = (await from.RunAsync("export", "--published-at", "-o", folder)).Ok();
        Assert.True((int)exported.Data!["steps"]! > (int)closure.Data["steps"]!);
        var yaml = File.ReadAllText(Path.Combine(folder, "plan.yaml"));
        Assert.Contains("create: article", yaml, StringComparison.Ordinal);
        Assert.Contains("publishedAt:", yaml, StringComparison.Ordinal);

        using var to = new CliSession(target);
        await to.LoginAsync();
        var applied = (await to.RunAsync("apply", Path.Combine(folder, "plan.yaml"))).Ok();
        var changeset = (string)applied.Data!["changeset"]!;
        var unconfirmed = await to.RunAsync("cs", "publish", changeset);
        Assert.True(unconfirmed.Exit == 6, unconfirmed.Out);
        (await to.RunAsync("cs", "publish", changeset, "--confirm", (string)unconfirmed.Problem["details"]!["confirmToken"]!)).Ok();

        var original = (await from.RunAsync("get", article, "--full")).Ok().Data!;
        var copy = (await to.RunAsync("get", article, "--full")).Ok().Data!;
        Assert.Equal(original["fields"]!.ToJsonString(), copy["fields"]!.ToJsonString());
        Assert.NotNull((string?)original["sys"]!["firstPublishedAt"]);
        Assert.Equal((string?)original["sys"]!["firstPublishedAt"], (string?)copy["sys"]!["firstPublishedAt"]);
        var nb = (await to.RunAsync("get", article, "--locale", "nb")).Ok().Data!["fields"]!;
        Assert.Equal("Lag på lag for høstturer", (string?)nb["heading"]);
        var page = JsonNode.Parse(await target.Query.GetStringAsync("sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes", TestContext.Current.CancellationToken))!;
        Assert.Equal(article, (string?)page["entry"]!["id"]);
    }

    [Fact]
    public async Task Export_puts_parents_first_and_siblings_in_tree_order_and_a_cycle_needs_no_extra_step()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        using var from = new CliSession(source);
        await from.LoginAsync();
        // A front page whose body links to a page under it (the link and the parent make a cycle), written as a plan
        // refers forward: the plan creates its entries before its first step.
        var folder = Directory.CreateDirectory(Path.Combine(from.Home, "cycle")).FullName;
        File.WriteAllText(Path.Combine(folder, "plan.yaml"), """
            version: 1
            namespace: 5d1b3c2a-7e4f-4a6b-9c8d-0e1f2a3b4c5d
            changeset: { title: Cycle }
            steps:
              - create: landingPage
                key: front
                site: main
                fields:
                  slug: front
                  heading: Front
                  body:
                    type: doc
                    attrs: { schemaVersion: 1 }
                    content:
                      - type: paragraph
                        content:
                          - type: text
                            text: The child
                            marks: [ { type: link, attrs: { kind: internal, ref: { $key: child } } } ]
              - create: landingPage
                key: child
                site: main
                parent: { $key: front }
                fields: { slug: child, heading: Child }
              - create: landingPage
                key: zed
                site: main
                parent: { $key: front }
                fields: { slug: zed, heading: Zed }
              - create: landingPage
                key: alpha
                site: main
                parent: { $key: front }
                fields: { slug: alpha, heading: Alpha }
            publish: true
            """);
        var applied = (await from.RunAsync("apply", Path.Combine(folder, "plan.yaml"))).Ok();
        var front = (string)applied.Data!["steps"]![0]!["entry"]!;
        var child = (string)applied.Data["steps"]![1]!["entry"]!;
        var alpha = (string)applied.Data["steps"]![3]!["entry"]!;
        Assert.Equal(["child", "zed", "alpha"], await ChildSlugsAsync(source, front));
        // The tree's order isn't the order the pages were made in: the export reads it from the tree's walk.
        // A published page's move is confirmed with its dry run's token (M14-A2).
        string? confirm;
        using (var dry = await source.Authoring.PostAsync($"entries/{child}/move?dryRun=true",
            new StringContent(new JsonObject { ["after"] = alpha }.ToJsonString(), System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken))
        {
            Assert.True(dry.IsSuccessStatusCode, await dry.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            confirm = dry.Headers.GetValues("Aronia-Confirm-Token").Single();
        }
        using (var request = new HttpRequestMessage(HttpMethod.Post, $"entries/{child}/move")
        {
            Content = new StringContent(new JsonObject { ["after"] = alpha }.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        })
        {
            request.Headers.Add("Aronia-Confirm-Token", confirm);
            using var moved = await source.Authoring.SendAsync(request, TestContext.Current.CancellationToken);
            Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }
        var order = new[] { "zed", "alpha", "child" };
        Assert.Equal(order, await ChildSlugsAsync(source, front));

        var exported = (await from.RunAsync("export", "--type", "landingPage", "-o", Path.Combine(from.Home, "export"))).Ok();
        Assert.Equal(4, (int)exported.Data!["steps"]!);
        var plan = File.ReadAllText(Path.Combine(from.Home, "export", "plan.yaml"));
        Assert.True(plan.IndexOf($"id: {front}", StringComparison.Ordinal) < plan.IndexOf($"id: {child}", StringComparison.Ordinal), plan);
        Assert.DoesNotContain("- set:", plan, StringComparison.Ordinal);

        using var to = new CliSession(target);
        await to.LoginAsync();
        var imported = (await to.RunAsync("apply", Path.Combine(from.Home, "export", "plan.yaml"))).Ok();
        var changeset = (string)imported.Data!["changeset"]!;
        var unconfirmed = await to.RunAsync("cs", "publish", changeset);
        (await to.RunAsync("cs", "publish", changeset, "--confirm", (string)unconfirmed.Problem["details"]!["confirmToken"]!)).Ok();
        var original = (await from.RunAsync("get", front, "--full")).Ok().Data!["fields"]!;
        var copy = (await to.RunAsync("get", front, "--full")).Ok().Data!["fields"]!;
        Assert.Equal(original.ToJsonString(), copy.ToJsonString());
        Assert.Equal(front, (string?)(await to.RunAsync("get", child)).Ok().Data!["sys"]!["parent"]);
        Assert.Equal(order, await ChildSlugsAsync(target, front));
    }

    [Fact]
    public async Task Export_into_a_seed_keeps_its_keys_and_texts_and_brings_back_what_changed()
    {
        await using var source = await SampleHost.StartAsync();
        using var cli = new CliSession(source);
        await cli.LoginAsync();
        var ns = Guid.Parse("3e8c1f2a-6b4d-4f7e-9a1c-2d3e4f5a6b7c");
        string Id(string key) => Aronia.Plans.DeterministicId.Create(ns, key).ToString();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "seed")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        File.WriteAllText(Path.Combine(folder, "texts", "front.md"), $"Hello, see [page a](aronia:{Id("a")}).\n");
        // Says what the export would, in other words (* for -), with a key link to the plan's front page: left as it is.
        File.WriteAllText(Path.Combine(folder, "texts", "b.md"), "* one, see [front](aronia:$front)\n* two\n");
        var byId = "0195f0c4-7d2e-7a10-8b3c-4d5e6f708192";
        var plan = Path.Combine(folder, "plan.yaml");
        File.WriteAllText(plan, $$"""
            # The seed: written with keys.
            version: 1
            namespace: {{ns}}
            changeset: { title: Seed }
            steps:
              # Shared entries.
              - create: author
                key: kari
                fields: { name: Kari Nordmann, bio: Writes. }
              # A key that can't be a key link (| ends a table cell): links to it stay aronia:<id>.
              - create: author
                key: "ola|n"
                fields: { name: Ola Nordmann }
              - create: landingPage
                key: front
                site: main
                fields:
                  slug: front
                  heading: Front
                  body: { $markdown: "@texts/front.md" }
              - create: landingPage
                key: a
                # A comment inside a step that changes.
                site: main
                parent: { $key: front }
                fields: { slug: a, heading: A }
              - create: landingPage
                key: b
                site: main
                parent: { $key: front }
                fields: { slug: b, heading: B, body: { $markdown: "@texts/b.md" } }
              - create: landingPage
                key: gone
                site: main
                parent: { $key: front }
                fields: { slug: gone, heading: Gone }

              # A page by id, without a key.
              - create: landingPage
                id: {{byId}}
                site: main
                parent: { $key: front }
                fields: { slug: d, heading: D }
              - create: newsPage
                key: news
                site: main
                parent: { $key: a }
                fields: { slug: news, heading: News }
              - create: siteSettings
                key: settings
                site: main
                fields:
                  newsPage: { $key: news }
              - create: menu
                key: main-menu
                site: main
                fields:
                  key: main
                  items:
                    - type: menuItem
                      key: out
                      fields: { label: Elsewhere, link: { kind: external, href: "https://example.com" } }
                    - type: menuItem
                      key: in
                      fields: { label: A, link: { kind: internal, ref: { $key: a } } }
              - create: hero
                key: shared-hero
                fields: { headline: Shared }
              - create: article
                key: art
                site: main
                fields:
                  slug: art
                  heading: Art
                  publishedOn: 2026-01-02
                  sections:
                    - type: hero
                      key: shared
                      sys: { ref: { $key: shared-hero } }
            publish: true
            """);
        (await cli.RunAsync("apply", plan)).Ok();

        // Edits made elsewhere: a heading, the front page's text, Norwegian variants, a page added (by id) and one
        // deleted, and b moved before a.
        var added = Guid.CreateVersion7().ToString();
        var edits = Path.Combine(cli.Home, "edits.yaml");
        File.WriteAllText(edits, $$"""
            version: 1
            changeset: { title: Edits }
            steps:
              - set: {{Id("a")}}
                fields: { heading: A changed }
              - set: {{Id("front")}}
                locale: nb
                fields: { slug: forside, heading: Forside }
              - set: {{Id("a")}}
                locale: nb
                fields: { slug: a-nb, heading: A på norsk }
              - set: {{Id("front")}}
                fields: { body: { $markdown: "New **body** with [a](aronia:{{Id("a")}}#install) and [c](aronia:{{added}}?tab=news#top) by [Ola](aronia:{{Id("ola|n")}})." } }
              - create: landingPage
                id: {{added}}
                site: main
                parent: {{Id("front")}}
                fields: { slug: c, heading: Page C }
              - delete: {{Id("gone")}}
              - move: {{Id("b")}}
                parent: {{Id("front")}}
                before: {{Id("a")}}
            publish: true
            """);
        (await cli.RunAsync("apply", edits)).Ok();
        Assert.Equal(["b", "a", "d", "c"], await ChildSlugsAsync(source, Id("front")));
        var original = File.ReadAllText(plan);

        var merged = (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(["landingPage-c"], merged.Data!["added"]!.AsArray().Select(k => (string?)k));
        Assert.Equal(["gone"], merged.Data["removed"]!.AsArray().Select(k => (string?)k));
        Assert.Equal(["texts/front.md"], merged.Data["texts"]!.AsArray().Select(k => (string?)k));
        Assert.Contains(merged.Envelope["meta"]!["warnings"]!.AsArray(), w => ((string?)w)!.Contains("Comments inside the steps that changed", StringComparison.Ordinal));
        var yaml = File.ReadAllText(plan);
        // Steps that didn't change are written as they were, with the comments before them: the author and the page by id
        // (no key added).
        foreach (var kept in new[] { "  # Shared entries.\n  - create: author\n    key: kari\n    fields: { name: Kari Nordmann, bio: Writes. }\n",
            $"\n  # A page by id, without a key.\n  - create: landingPage\n    id: {byId}\n", "fields: { label: Elsewhere, link: { kind: external, href: \"https://example.com\" } }\n" })
        {
            Assert.Contains(kept, yaml, StringComparison.Ordinal);
        }
        // The settings, the menu with its links (no computed url) and the article with its shared component (by $key, without
        // the fields read with it).
        var settings = original.IndexOf("  - create: siteSettings", StringComparison.Ordinal);
        Assert.Contains(original[settings..original.IndexOf("publish: true", settings, StringComparison.Ordinal)], yaml, StringComparison.Ordinal);
        Assert.EndsWith("publish: true\n", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("A comment inside a step that changes", yaml, StringComparison.Ordinal);
        Assert.Equal("* one, see [front](aronia:$front)\n* two\n", File.ReadAllText(Path.Combine(folder, "texts", "b.md")));
        Assert.StartsWith("# The seed: written with keys.\n", yaml, StringComparison.Ordinal);
        // Links to the plan's entries come back as key links with their anchor when they have no query; a query stays an id link.
        Assert.Equal($"New **body** with [a](aronia:$a#install) and [c](aronia:{added}?tab=news#top) by [Ola](aronia:{Id("ola|n")}).\n", File.ReadAllText(Path.Combine(folder, "texts", "front.md")));
        Assert.Contains("$markdown: \"@texts/front.md\"", yaml, StringComparison.Ordinal);
        Assert.Contains("heading: A changed", yaml, StringComparison.Ordinal);
        Assert.Contains("heading: A på norsk", yaml, StringComparison.Ordinal);
        Assert.Contains($"key: landingPage-c\n    id: {added}", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("gone", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain(Id("front"), yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("email", yaml, StringComparison.Ordinal);
        // b's steps come before a's now, so a fresh database gets the tree's order.
        Assert.True(yaml.IndexOf("key: b", StringComparison.Ordinal) < yaml.IndexOf("key: a\n", StringComparison.Ordinal), yaml);

        // Applied again where it came from, the plan changes nothing; applied to an empty database, it makes the same pages.
        var again = (await cli.RunAsync("apply", plan)).Ok();
        Assert.All(again.Data!["steps"]!.AsArray(), s => Assert.Equal("unchanged", (string?)s!["outcome"]));
        await using var target = await SampleHost.StartAsync();
        using var to = new CliSession(target);
        await to.LoginAsync();
        (await to.RunAsync("apply", plan)).Ok();
        Assert.Equal(["b", "a", "d", "c"], await ChildSlugsAsync(target, Id("front")));
        Assert.Equal((await cli.RunAsync("get", Id("front"), "--full")).Ok().Data!["fields"]!.ToJsonString(), (await to.RunAsync("get", Id("front"), "--full")).Ok().Data!["fields"]!.ToJsonString());
        Assert.Equal("A på norsk", (string?)(await to.RunAsync("get", Id("a"), "--locale", "nb")).Ok().Data!["fields"]!["heading"]);
    }

    private static async Task<List<string>> ChildSlugsAsync(Aronia.Testing.AroniaTestHost host, string parent)
    {
        var tree = JsonNode.Parse(await host.Query.GetStringAsync($"sites/main/tree?root={parent}&depth=1&limit=500&select=slug", TestContext.Current.CancellationToken))!;
        return [.. tree["items"]!.AsArray().Skip(1).Select(c => (string)c!["fields"]!["slug"]!)];
    }

    [Fact]
    public async Task Plan_file_references_are_read_relative_to_the_plan_and_never_leave_its_folder()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "plans")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        File.WriteAllText(Path.Combine(folder, "texts", "bio.md"), "Writes **plans**.");
        File.WriteAllText(Path.Combine(cli.Home, "secret.md"), "Outside the plan's folder.");
        string Plan(string reference) => $$"""
            version: 1
            namespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d
            changeset: { title: Files }
            steps:
              - create: landingPage
                key: page
                site: main
                fields:
                  slug: home
                  heading: Home
                  body: { $markdown: "{{reference}}" }
            """;
        File.WriteAllText(Path.Combine(folder, "good.yaml"), Plan("@texts/bio.md"));
        var good = (await cli.RunAsync("apply", Path.Combine(folder, "good.yaml"))).Ok();
        var page = (string)good.Data!["steps"]![0]!["entry"]!;
        var body = (await cli.RunAsync("get", page, "--path", "body", "--changeset", (string)good.Data["changeset"]!)).Ok().Data!;
        Assert.Equal("plans", (string?)body["content"]![0]!["content"]![1]!["text"]);

        foreach (var escaping in new[] { "@../secret.md", "@texts/../../secret.md", "@/etc/secret.md" })
        {
            File.WriteAllText(Path.Combine(folder, "bad.yaml"), Plan(escaping));
            var refused = await cli.RunAsync("apply", Path.Combine(folder, "bad.yaml"));
            Assert.Equal(1, refused.Exit);
            Assert.Equal("badInput", (string?)refused.Problem["reason"]);
        }
        // The CLI's marker for a local file can't be written in a plan: it would upload any file the CLI can read.
        File.WriteAllText(Path.Combine(folder, "forged.json"), """
            { "version": 1, "namespace": "0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d", "changeset": { "title": "Forged" },
              "steps": [ { "create": "author", "key": "a", "fields": { "name": "A", "portrait": { "$asset": { "$localFile": "/etc/hostname", "name": "x.jpg" } } } } ] }
            """);
        var forged = await cli.RunAsync("apply", Path.Combine(folder, "forged.json"));
        Assert.Equal(1, forged.Exit);
        Assert.Equal("badPlan", (string?)forged.Problem["reason"]);
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(folder, "texts", "linked.md"), Path.Combine(cli.Home, "secret.md"));
            File.WriteAllText(Path.Combine(folder, "linked.yaml"), Plan("@texts/linked.md"));
            var linked = await cli.RunAsync("apply", Path.Combine(folder, "linked.yaml"));
            Assert.Equal("badInput", (string?)linked.Problem["reason"]);
        }
    }

    [Fact]
    public async Task Plan_html_warnings_show_in_dry_runs_confirmations_and_text()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "html-warnings")).FullName;
        var plan = Path.Combine(folder, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c8e
            changeset: { title: HTML warnings }
            publish: true
            steps:
              - create: landingPage
                key: page
                site: main
                fields:
                  slug: html-warnings
                  heading: HTML warnings
                  body: { $html: "<p>ok <span>inside</span></p>" }
            """);
        var dry = (await cli.RunAsync("apply", plan, "--dry-run", "--json")).Ok();
        Assert.Contains(dry.Envelope["meta"]!["warnings"]!.AsArray(), w => (string?)w!["code"] == "htmlUnsupported" && ((string?)w["message"])!.Contains("element span", StringComparison.Ordinal));
        var dryData = dry.Data!["warnings"]!.AsArray();
        Assert.Contains(dryData, w => (string?)w!["code"] == "htmlUnsupported" && (string?)w["path"] == "/steps/0/fields/body/content/0");
        var dryText = (await cli.RunAsync("apply", plan, "--dry-run", "--text")).Ok();
        Assert.Contains("warning: Step 0 (create 'page'):", dryText.Error, StringComparison.Ordinal);
        var applied = (await cli.RunAsync("apply", plan, "--text")).Ok();
        Assert.Contains("warning: Step 0 (create 'page'):", applied.Error, StringComparison.Ordinal);
        // An agent publishing a plan confirms it from its dry run; the warnings are in that dry run and the confirmation.
        using var agent = new CliSession(host, agent: true);
        await agent.LoginAsync(agent: true);
        var agentPlan = Path.Combine(folder, "agent-plan.yaml");
        var pageId = Aronia.Plans.DeterministicId.Create(Guid.Parse("0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c8e"), "page").ToString();
        File.WriteAllText(agentPlan, $$"""
            version: 1
            namespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c9f
            changeset: { title: Agent HTML warnings }
            publish: true
            steps:
              - set: {{pageId}}
                fields:
                  body: { $html: "<p>agent <span>inside</span></p>" }
            """);
        var agentDry = (await agent.RunAsync("apply", agentPlan, "--dry-run", "--json")).Ok();
        Assert.Contains(agentDry.Envelope["meta"]!["warnings"]!.AsArray(), w => (string?)w!["code"] == "htmlUnsupported");
        var token = (string?)agentDry.Envelope["meta"]!["confirmToken"] ?? throw new Xunit.Sdk.XunitException("no confirm token from the dry run");
        var confirmed = (await agent.RunAsync("apply", agentPlan, "--confirm", token, "--json")).Ok();
        Assert.Contains(confirmed.Envelope["meta"]!["warnings"]!.AsArray(), w => (string?)w!["code"] == "htmlUnsupported" && ((string?)w["message"])!.Contains("element span", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_plan_reads_html_from_its_folder_and_never_outside_it()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "html-plan")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        File.WriteAllText(Path.Combine(folder, "texts", "page.html"), "<h2>Imported</h2><p>Hello <strong>HTML</strong>.</p>");
        File.WriteAllText(Path.Combine(cli.Home, "secret.html"), "<p>Outside the plan.</p>");
        string Plan(string reference) => $$"""
            version: 1
            namespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c7e
            changeset: { title: HTML }
            publish: true
            steps:
              - create: landingPage
                key: page
                site: main
                fields:
                  slug: imported
                  heading: Imported
                  body: { $html: "{{reference}}" }
            """;
        var plan = Path.Combine(folder, "plan.yaml");
        File.WriteAllText(plan, Plan("@texts/page.html"));
        var applied = (await cli.RunAsync("apply", plan)).Ok();
        var page = (string)applied.Data!["steps"]![0]!["entry"]!;
        var body = (await cli.RunAsync("get", page, "--path", "body", "--changeset", (string)applied.Data["changeset"]!)).Ok().Data!;
        Assert.Equal("heading", (string?)body["content"]![0]!["type"]);
        Assert.Equal("Imported", (string?)body["content"]![0]!["content"]![0]!["text"]);
        Assert.Equal("bold", (string?)body["content"]![1]!["content"]![1]!["marks"]![0]!["type"]);
        // Export writes the unchanged step back as it was: the HTML file and its $html reference stay.
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Contains("$html: \"@texts/page.html\"", File.ReadAllText(plan), StringComparison.Ordinal);
        Assert.Equal("<h2>Imported</h2><p>Hello <strong>HTML</strong>.</p>", File.ReadAllText(Path.Combine(folder, "texts", "page.html")));

        foreach (var escaping in new[] { "@../secret.html", "@texts/../../secret.html", "@/etc/secret.html" })
        {
            File.WriteAllText(Path.Combine(folder, "bad.yaml"), Plan(escaping));
            var refused = await cli.RunAsync("apply", Path.Combine(folder, "bad.yaml"));
            Assert.Equal(1, refused.Exit);
            Assert.Equal("badInput", (string?)refused.Problem["reason"]);
        }
    }

    [Fact]
    public async Task A_plan_with_refused_images_names_them_together_and_applies_nothing()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "photo-plan")).FullName;
        var photos = Directory.CreateDirectory(Path.Combine(folder, "photos")).FullName;
        File.Copy(Repo.PathOf("samples", "seed", "files", "autumn-fjord.jpg"), Path.Combine(photos, "good.jpg"));
        File.WriteAllBytes(Path.Combine(photos, "broken-a.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]);
        File.WriteAllBytes(Path.Combine(photos, "broken-b.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, 4, 5, 6]);
        var plan = Path.Combine(folder, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6e
            changeset: { title: Photos }
            steps:
              - create: article
                key: a
                site: main
                locale: en
                fields:
                  heading: A
                  publishedOn: 2026-01-01
                  slug: a
                  hero: { $asset: "@photos/good.jpg", alt: A }
              - create: article
                key: b
                site: main
                locale: en
                fields:
                  heading: B
                  publishedOn: 2026-01-02
                  slug: b
                  hero: { $asset: "@photos/broken-a.jpg", alt: B }
              - create: article
                key: c
                site: main
                locale: en
                fields:
                  heading: C
                  publishedOn: 2026-01-03
                  slug: c
                  hero: { $asset: "@photos/broken-b.jpg", alt: C }
            """);
        var refused = await cli.RunAsync("apply", plan);
        Assert.Equal(1, refused.Exit);
        Assert.Equal("usage", (string?)refused.Problem["code"]);
        Assert.Equal("badUpload", (string?)refused.Problem["reason"]);
        var message = (string)refused.Problem["message"]!;
        Assert.Contains("2 of the plan's files were refused", message, StringComparison.Ordinal);
        Assert.Contains("photos/broken-a.jpg", message, StringComparison.Ordinal);
        Assert.Contains("photos/broken-b.jpg", message, StringComparison.Ordinal);
        var files = refused.Problem["details"]!["files"]!.AsArray();
        Assert.Equal(2, files.Count);
        Assert.Equal(["photos/broken-a.jpg", "photos/broken-b.jpg"], files.Select(f => (string?)f!["path"]));
        Assert.All(files, f =>
        {
            Assert.Equal("badUpload", (string?)f!["reason"]);
            Assert.False(string.IsNullOrWhiteSpace((string?)f["message"]));
        });
        Assert.Contains(cli.Requests, r => r.StartsWith("POST /api/authoring/v1/uploads", StringComparison.Ordinal));
        Assert.DoesNotContain(cli.Requests, r => r.Contains("plans/apply", StringComparison.Ordinal));
        var listed = JsonNode.Parse(await host.Query.GetStringAsync("entries?site=main&type=article", TestContext.Current.CancellationToken))!;
        Assert.Empty(listed["items"]!.AsArray());
        Assert.Empty((await host.ExecuteAsync(new Operations.Changesets.ListChangesets { Limit = 100 })).Items);
    }

    [Fact]
    public async Task Apply_with_files_reads_asset_and_blob_paths_in_that_folder_and_markdown_beside_the_plan()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "plan")).FullName;
        var files = Directory.CreateDirectory(Path.Combine(cli.Home, "sources")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        Directory.CreateDirectory(Path.Combine(files, "photos"));
        File.WriteAllText(Path.Combine(folder, "texts", "story.md"), "Read from the plan folder.");
        File.Copy(Repo.PathOf("samples", "seed", "files", "autumn-fjord.jpg"), Path.Combine(files, "photos", "hero.jpg"));
        var plan = Path.Combine(folder, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 2f8e6c4a-1b3d-4e5f-9a7b-8c0d1e2f3a4b
            changeset: { title: Files elsewhere }
            steps:
              - create: image
                key: photo
                locale: en
                fields:
                  blob: { $blob: "@photos/hero.jpg" }
              - create: article
                key: story
                site: main
                locale: en
                fields:
                  slug: story
                  heading: Story
                  publishedOn: 2026-01-01
                  hero: { $asset: "@photos/hero.jpg", alt: A lead image }
                  body: { $markdown: "@texts/story.md" }
            """);
        var applied = (await cli.RunAsync("apply", plan, "--files", files)).Ok();
        Assert.Equal(["created", "created"], applied.Data!["steps"]!.AsArray().Select(s => (string?)s!["outcome"]));
        var changeset = (string)applied.Data!["changeset"]!;
        var image = (string)applied.Data!["steps"]![0]!["entry"]!;
        var imageRead = (await cli.RunAsync("get", image, "--locale", "en", "--changeset", changeset)).Ok().Data!;
        Assert.Equal("hero.jpg", (string?)imageRead["fields"]!["blob"]!["name"]);
        var article = (string)applied.Data["steps"]![1]!["entry"]!;
        var read = (await cli.RunAsync("get", article, "--locale", "en", "--full", "--changeset", changeset)).Ok().Data!;
        Assert.Contains("Read from the plan folder.", read["fields"]!["body"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.NotNull(read["fields"]!["hero"]);
    }

    [Fact]
    public async Task Apply_with_files_refuses_references_that_leave_the_files_folder_or_the_plan_folder()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "plan")).FullName;
        var files = Directory.CreateDirectory(Path.Combine(cli.Home, "sources")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        Directory.CreateDirectory(Path.Combine(files, "photos"));
        File.Copy(Repo.PathOf("samples", "seed", "files", "autumn-fjord.jpg"), Path.Combine(files, "photos", "hero.jpg"));
        File.WriteAllText(Path.Combine(cli.Home, "secret.jpg"), "outside");
        File.WriteAllText(Path.Combine(cli.Home, "secret.md"), "outside");
        var plan = Path.Combine(folder, "plan.yaml");
        string Plan(string hero, string body) => $$"""
            version: 1
            namespace: 2f8e6c4a-1b3d-4e5f-9a7b-8c0d1e2f3a4b
            changeset: { title: Escapes }
            steps:
              - create: article
                key: story
                site: main
                locale: en
                fields:
                  slug: story
                  heading: Story
                  publishedOn: 2026-01-01
                  hero: { $asset: "{{hero}}", alt: A lead image }
                  body: { $markdown: "{{body}}" }
            """;
        foreach (var escaping in new[] { "@../secret.jpg", "@photos/../../secret.jpg", @"@photos\\..\\..\\secret.jpg", "@" + Path.Combine(cli.Home, "secret.jpg") })
        {
            File.WriteAllText(plan, Plan(escaping, "@texts/story.md"));
            var refused = await cli.RunAsync("apply", plan, "--files", files);
            Assert.Equal(1, refused.Exit);
            Assert.Equal("badInput", (string?)refused.Problem["reason"]);
        }
        File.WriteAllText(plan, Plan("@photos/hero.jpg", "@../secret.md"));
        var markdown = await cli.RunAsync("apply", plan, "--files", files);
        Assert.Equal(1, markdown.Exit);
        Assert.Equal("badInput", (string?)markdown.Problem["reason"]);
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(files, "photos", "linked.jpg"), Path.Combine(cli.Home, "secret.jpg"));
            File.WriteAllText(plan, Plan("@photos/linked.jpg", "@texts/story.md"));
            var linked = await cli.RunAsync("apply", plan, "--files", files);
            Assert.Equal(1, linked.Exit);
            Assert.Equal("badInput", (string?)linked.Problem["reason"]);
        }
    }

    [Fact]
    public async Task Skip_refused_files_leaves_out_optional_fields_with_a_warning_and_refuses_required_ones()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "skip-plan")).FullName;
        var photos = Directory.CreateDirectory(Path.Combine(folder, "photos")).FullName;
        File.Copy(Repo.PathOf("samples", "seed", "files", "autumn-fjord.jpg"), Path.Combine(photos, "good.jpg"));
        File.WriteAllBytes(Path.Combine(photos, "broken-a.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]);
        File.WriteAllBytes(Path.Combine(photos, "broken-b.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, 4, 5, 6]);
        var plan = Path.Combine(folder, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 8a3b5c7d-2e4f-4a6b-9c8d-0e1f2a3b4c5d
            changeset: { title: Skip optional }
            steps:
              - create: article
                key: good
                site: main
                locale: en
                fields:
                  slug: good
                  heading: Good
                  publishedOn: 2026-01-01
                  hero: { $asset: "@photos/good.jpg", alt: Good }
              - create: article
                key: a
                site: main
                locale: en
                fields:
                  slug: a
                  heading: A
                  publishedOn: 2026-01-02
                  hero: { $asset: "@photos/broken-a.jpg", alt: A }
              - create: article
                key: b
                site: main
                locale: en
                fields:
                  slug: b
                  heading: B
                  publishedOn: 2026-01-03
                  hero: { $asset: "@photos/broken-b.jpg", alt: B }
            """);
        var applied = (await cli.RunAsync("apply", plan, "--skip-refused-files")).Ok();
        Assert.Equal(["created", "created", "created"], applied.Data!["steps"]!.AsArray().Select(s => (string?)s!["outcome"]));
        var warnings = applied.Envelope["meta"]!["warnings"]!.AsArray();
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => Assert.Equal("skippedFile", (string?)w!["code"]));
        Assert.Contains(warnings, w => (string?)w!["path"] == "/steps/1/fields/hero"
            && ((string?)w["message"])!.Contains("Step 1 (create 'a')", StringComparison.Ordinal)
            && ((string?)w["message"])!.Contains("hero", StringComparison.Ordinal)
            && ((string?)w["message"])!.Contains("photos/broken-a.jpg", StringComparison.Ordinal));
        Assert.Contains(warnings, w => (string?)w!["path"] == "/steps/2/fields/hero"
            && ((string?)w["message"])!.Contains("photos/broken-b.jpg", StringComparison.Ordinal));
        Assert.Contains(cli.Requests, r => r.Contains("plans/apply", StringComparison.Ordinal));
        var changeset = (string)applied.Data!["changeset"]!;
        var skipped = (string)applied.Data["steps"]![1]!["entry"]!;
        var read = (await cli.RunAsync("get", skipped, "--locale", "en", "--changeset", changeset)).Ok().Data!;
        Assert.Null(read["fields"]!["hero"]);
        var good = (string)applied.Data["steps"]![0]!["entry"]!;
        Assert.NotNull((await cli.RunAsync("get", good, "--locale", "en", "--changeset", changeset)).Ok().Data!["fields"]!["hero"]);

        // A refused file in a required field refuses the plan as before, naming the file and applying nothing.
        cli.Requests.Clear();
        File.WriteAllText(Path.Combine(folder, "required.yaml"), """
            version: 1
            namespace: 8a3b5c7d-2e4f-4a6b-9c8d-0e1f2a3b4c5e
            changeset: { title: Required file }
            steps:
              - create: article
                key: req
                site: main
                locale: en
                fields:
                  slug: req
                  heading: { $asset: "@photos/broken-b.jpg" }
                  publishedOn: 2026-01-04
            """);
        var refused = await cli.RunAsync("apply", Path.Combine(folder, "required.yaml"), "--skip-refused-files");
        Assert.Equal(1, refused.Exit);
        Assert.Equal("usage", (string?)refused.Problem["code"]);
        Assert.Equal("badUpload", (string?)refused.Problem["reason"]);
        var files = refused.Problem["details"]!["files"]!.AsArray();
        Assert.Equal(["photos/broken-b.jpg"], files.Select(f => (string?)f!["path"]));
        Assert.Contains("/steps/0/fields/heading", (string?)refused.Problem["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain(cli.Requests, r => r.Contains("plans/apply", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Skip_refused_files_never_skips_a_host_error()
    {
        await using var host = await Aronia.Testing.AroniaTestHost.StartAsync<Example.Model.ExampleModel>(cms => cms.AddSite<Example.Model.MainSite>());
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "host-error")).FullName;
        var photos = Directory.CreateDirectory(Path.Combine(folder, "photos")).FullName;
        File.WriteAllBytes(Path.Combine(photos, "broken.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]);
        var plan = Path.Combine(folder, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 8a3b5c7d-2e4f-4a6b-9c8d-0e1f2a3b4c5f
            changeset: { title: Host error }
            steps:
              - create: article
                key: a
                site: main
                locale: en
                fields:
                  slug: a
                  heading: A
                  publishedOn: 2026-01-01
                  hero: { $asset: "@photos/broken.jpg", alt: A }
            """);
        var failed = await cli.RunAsync("apply", plan, "--skip-refused-files");
        Assert.Equal(1, failed.Exit);
        Assert.Equal("usage", (string?)failed.Problem["code"]);
        Assert.Equal("notSupported", (string?)failed.Problem["reason"]);
        Assert.DoesNotContain(cli.Requests, r => r.Contains("plans/apply", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Skip_refused_files_never_takes_a_host_that_cant_store_files_for_a_refusal()
    {
        // The staging folder can't be made: every upload fails, whatever its bytes.
        var file = Path.GetTempFileName();
        await using var host = await SampleHost.StartAsync(new Dictionary<string, string?> { ["Aronia:Media:StagingDirectory"] = Path.Combine(file, "staging") });
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        File.Copy(Repo.PathOf("samples", "seed", "files", "autumn-fjord.jpg"), Path.Combine(cli.Home, "good.jpg"));
        var plan = Path.Combine(cli.Home, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 8a3b5c7d-2e4f-4a6b-9c8d-0e1f2a3b4c60
            changeset: { title: Broken host }
            steps:
              - create: article
                key: a
                site: main
                locale: en
                fields:
                  slug: a
                  heading: A
                  publishedOn: 2026-01-01
                  hero: { $asset: "@good.jpg", alt: A }
            """);
        var failed = await cli.RunAsync("apply", plan, "--skip-refused-files");
        Assert.Equal("unavailable", (string?)failed.Problem["code"]);
        Assert.Equal("blobStoreUnavailable", (string?)failed.Problem["reason"]);
        Assert.DoesNotContain(cli.Requests, r => r.Contains("plans/apply", StringComparison.Ordinal));
        File.Delete(file);
    }

    [Fact]
    public async Task Skip_refused_files_refuses_an_asset_entry_whose_own_file_was_refused()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        File.WriteAllBytes(Path.Combine(cli.Home, "broken.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]);
        var plan = Path.Combine(cli.Home, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 8a3b5c7d-2e4f-4a6b-9c8d-0e1f2a3b4c61
            changeset: { title: An empty image }
            steps:
              - create: image
                key: photo
                locale: en
                fields:
                  blob: { $blob: "@broken.jpg" }
                  alt: A lake
              - create: article
                key: a
                site: main
                locale: en
                fields:
                  slug: a
                  heading: A
                  publishedOn: 2026-01-01
                  hero: { $key: photo }
            """);
        var refused = await cli.RunAsync("apply", plan, "--skip-refused-files");
        Assert.Equal(1, refused.Exit);
        Assert.Equal("badUpload", (string?)refused.Problem["reason"]);
        Assert.Equal(["/steps/0/fields/blob"], refused.Problem["details"]!["notSkippable"]!.AsArray().Select(p => (string?)p));
        Assert.DoesNotContain(cli.Requests, r => r.Contains("plans/apply", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Skip_refused_files_reads_an_entry_when_the_plans_changeset_is_not_made_yet()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        File.WriteAllBytes(Path.Combine(cli.Home, "broken.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]);
        var article = (string)(await cli.RunAsync("create", "article", "slug=a", "heading=A", "publishedOn=2026-01-01", "--site", "main", "--locale", "en", "--shared")).Ok().Data!["entry"]!["id"]!;
        var plan = Path.Combine(cli.Home, "plan.yaml");
        File.WriteAllText(plan, $$"""
            version: 1
            changeset: { title: Named by the plan, id: 5d0f7e1a-6b2c-4d3e-8f90-a1b2c3d4e5f6 }
            steps:
              - set: {{article}}
                locale: en
                fields:
                  heading: B
                  hero: { $asset: "@broken.jpg", alt: A }
            """);
        // A dry run answers the same, and keeps nothing.
        var dry = (await cli.RunAsync("apply", plan, "--skip-refused-files", "--dry-run")).Ok();
        Assert.Equal("/steps/0/fields/hero", (string?)Assert.Single(dry.Envelope["meta"]!["warnings"]!.AsArray(), w => (string?)w!["code"] == "skippedFile")!["path"]);
        var applied = (await cli.RunAsync("apply", plan, "--skip-refused-files")).Ok();
        Assert.Equal("/steps/0/fields/hero", (string?)Assert.Single(applied.Envelope["meta"]!["warnings"]!.AsArray(), w => (string?)w!["code"] == "skippedFile")!["path"]);
        Assert.Equal("updated", (string?)applied.Data!["steps"]![0]!["outcome"]);
    }

    [Fact]
    public async Task Asset_file_errors_without_files_name_the_plans_folder_not_a_files_folder()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "asset-errors")).FullName;
        File.WriteAllText(Path.Combine(cli.Home, "secret.jpg"), "outside");
        var plan = Path.Combine(folder, "plan.yaml");
        string Plan(string asset) => $$"""
            version: 1
            namespace: 4b7c8d9e-1f2a-4b3c-9d5e-6f7a8b9c0d1e
            changeset: { title: Asset errors }
            steps:
              - create: article
                key: story
                site: main
                locale: en
                fields:
                  slug: story
                  heading: Story
                  publishedOn: 2026-01-01
                  hero: { $asset: "{{asset}}", alt: Lead }
            """;
        File.WriteAllText(plan, Plan("@../secret.jpg"));
        var escaping = await cli.RunAsync("apply", plan);
        Assert.Equal(1, escaping.Exit);
        Assert.Equal("badInput", (string?)escaping.Problem["reason"]);
        Assert.Contains("the plan's folder", (string?)escaping.Problem["message"], StringComparison.Ordinal);
        Assert.Contains("plan file", (string?)escaping.Problem["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain("--files", (string?)escaping.Problem["hint"], StringComparison.Ordinal);

        File.WriteAllText(plan, Plan("@photos/missing.jpg"));
        var missing = await cli.RunAsync("apply", plan);
        Assert.Equal(1, missing.Exit);
        Assert.Equal("fileNotFound", (string?)missing.Problem["reason"]);
        Assert.Contains("plan file's folder", (string?)missing.Problem["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain("--files", (string?)missing.Problem["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain(cli.Requests, r => r.Contains("plans/apply", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Apply_with_files_refuses_a_missing_or_non_directory_folder()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "files-missing")).FullName;
        var plan = Path.Combine(folder, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 4b7c8d9e-1f2a-4b3c-9d5e-6f7a8b9c0d1f
            changeset: { title: Missing files folder }
            steps:
              - create: author
                key: kari
                fields: { name: Kari Nordmann }
            """);
        var absent = Path.Combine(cli.Home, "no-such-folder");
        var missing = await cli.RunAsync("apply", plan, "--files", absent);
        Assert.Equal(1, missing.Exit);
        Assert.Equal("fileNotFound", (string?)missing.Problem["reason"]);
        Assert.Contains("no-such-folder", (string?)missing.Problem["message"], StringComparison.Ordinal);
        Assert.Contains("--files", (string?)missing.Problem["hint"], StringComparison.Ordinal);

        var file = Path.Combine(cli.Home, "not-a-folder");
        File.WriteAllText(file, "a file, not a folder");
        var notFolder = await cli.RunAsync("apply", plan, "--files", file);
        Assert.Equal(1, notFolder.Exit);
        Assert.Equal("fileNotFound", (string?)notFolder.Problem["reason"]);
        Assert.Contains("not-a-folder", (string?)notFolder.Problem["message"], StringComparison.Ordinal);
        Assert.DoesNotContain(cli.Requests, r => r.Contains("plans/apply", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Seed_with_files_reads_from_that_folder_and_skips_refused_optional_files()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var seedFolder = Directory.CreateDirectory(Path.Combine(cli.Home, "seed")).FullName;
        var sources = Directory.CreateDirectory(Path.Combine(cli.Home, "sources")).FullName;
        Directory.CreateDirectory(Path.Combine(sources, "photos"));
        File.Copy(Repo.PathOf("samples", "seed", "files", "autumn-fjord.jpg"), Path.Combine(sources, "photos", "hero.jpg"));
        File.WriteAllBytes(Path.Combine(sources, "photos", "broken.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]);
        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"),
            """{ "environments": { "local": { "url": "http://localhost" } }, "seed": "seed/plan.yaml" }""");
        var plan = Path.Combine(seedFolder, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 6a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d
            changeset: { title: Seed with files }
            publish: false
            steps:
              - create: image
                key: photo
                locale: en
                fields:
                  blob: { $blob: "@photos/hero.jpg" }
              - create: article
                key: story
                site: main
                locale: en
                fields:
                  slug: story
                  heading: Story
                  publishedOn: 2026-01-01
                  hero: { $asset: "@photos/hero.jpg", alt: Lead }
            """);
        var seeded = (await cli.RunAsync("seed", "--files", sources)).Ok();
        Assert.Equal(["created", "created"], seeded.Data!["steps"]!.AsArray().Select(s => (string?)s!["outcome"]));
        var changeset = (string)seeded.Data!["changeset"]!;
        var image = (string)seeded.Data["steps"]![0]!["entry"]!;
        Assert.Equal("hero.jpg", (string?)(await cli.RunAsync("get", image, "--locale", "en", "--changeset", changeset)).Ok().Data!["fields"]!["blob"]!["name"]);

        File.WriteAllText(plan, """
            version: 1
            namespace: 6a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4e
            changeset: { title: Seed skipping a refused file }
            publish: false
            steps:
              - create: article
                key: story
                site: main
                locale: en
                fields:
                  slug: story
                  heading: Story
                  publishedOn: 2026-01-01
                  hero: { $asset: "@photos/broken.jpg", alt: Lead }
            """);
        var skipped = (await cli.RunAsync("seed", "--files", sources, "--skip-refused-files")).Ok();
        var warning = Assert.Single(skipped.Envelope["meta"]!["warnings"]!.AsArray());
        Assert.Equal("skippedFile", (string?)warning!["code"]);
        Assert.Equal("/steps/0/fields/hero", (string?)warning["path"]);
        Assert.Equal("photos/broken.jpg", (string?)warning["file"]);
        var skippedChangeset = (string)skipped.Data!["changeset"]!;
        var article = (string)skipped.Data["steps"]![0]!["entry"]!;
        Assert.Null((await cli.RunAsync("get", article, "--locale", "en", "--changeset", skippedChangeset)).Ok().Data!["fields"]!["hero"]);
    }

    [Fact]
    public async Task Skip_refused_files_removes_the_same_refused_file_from_every_optional_field()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "same-file")).FullName;
        var photos = Directory.CreateDirectory(Path.Combine(folder, "photos")).FullName;
        File.WriteAllBytes(Path.Combine(photos, "broken.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]);
        var plan = Path.Combine(folder, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 7b2c3d4e-5f6a-4b7c-9d8e-0f1a2b3c4d5e
            changeset: { title: Same refused file }
            steps:
              - create: article
                key: a
                site: main
                locale: en
                fields:
                  slug: a
                  heading: A
                  publishedOn: 2026-01-01
                  hero: { $asset: "@photos/broken.jpg", alt: A }
              - create: article
                key: b
                site: main
                locale: en
                fields:
                  slug: b
                  heading: B
                  publishedOn: 2026-01-02
                  hero: { $asset: "@photos/broken.jpg", alt: B }
            """);
        var applied = (await cli.RunAsync("apply", plan, "--skip-refused-files")).Ok();
        Assert.Equal(["created", "created"], applied.Data!["steps"]!.AsArray().Select(s => (string?)s!["outcome"]));
        var warnings = applied.Envelope["meta"]!["warnings"]!.AsArray();
        Assert.Equal(2, warnings.Count);
        Assert.Equal(["/steps/0/fields/hero", "/steps/1/fields/hero"], warnings.Select(w => (string?)w!["path"]));
        Assert.All(warnings, w => Assert.Equal("photos/broken.jpg", (string?)w!["file"]));
        Assert.Equal(1, cli.Requests.Count(r => r.StartsWith("POST /api/authoring/v1/uploads", StringComparison.Ordinal)));
        var changeset = (string)applied.Data!["changeset"]!;
        foreach (var step in applied.Data["steps"]!.AsArray())
        {
            var entry = (string)step!["entry"]!;
            Assert.Null((await cli.RunAsync("get", entry, "--locale", "en", "--changeset", changeset)).Ok().Data!["fields"]!["hero"]);
        }
    }

    [Fact]
    public async Task Skip_refused_files_reads_an_entry_that_exists_only_in_the_plans_changeset()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "changeset-only")).FullName;
        var photos = Directory.CreateDirectory(Path.Combine(folder, "photos")).FullName;
        File.Copy(Repo.PathOf("samples", "seed", "files", "autumn-fjord.jpg"), Path.Combine(photos, "good.jpg"));
        File.WriteAllBytes(Path.Combine(photos, "broken.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]);
        var first = Path.Combine(folder, "first.yaml");
        File.WriteAllText(first, """
            version: 1
            namespace: 8c3d4e5f-6a7b-4c8d-9e0f-1a2b3c4d5e6f
            changeset: { title: Changeset-only entry }
            publish: false
            steps:
              - create: image
                key: photo
                locale: en
                fields:
                  blob: { $blob: "@photos/good.jpg" }
            """);
        var created = (await cli.RunAsync("apply", first)).Ok();
        var changeset = (string)created.Data!["changeset"]!;
        var image = (string)created.Data["steps"]![0]!["entry"]!;
        var second = Path.Combine(folder, "second.yaml");
        File.WriteAllText(second, $$"""
            version: 1
            namespace: 8c3d4e5f-6a7b-4c8d-9e0f-1a2b3c4d5e6f
            changeset:
              title: Skip in the same changeset
              id: {{changeset}}
            publish: false
            steps:
              - set: {{image}}
                fields:
                  blob: { $blob: "@photos/broken.jpg" }
            """);
        var applied = (await cli.RunAsync("apply", second, "--skip-refused-files")).Ok();
        var warning = Assert.Single(applied.Envelope["meta"]!["warnings"]!.AsArray());
        Assert.Equal("skippedFile", (string?)warning!["code"]);
        Assert.Equal("/steps/0/fields/blob", (string?)warning["path"]);
        Assert.Equal("photos/broken.jpg", (string?)warning["file"]);
        Assert.Equal("good.jpg", (string?)(await cli.RunAsync("get", image, "--locale", "en", "--changeset", changeset)).Ok().Data!["fields"]!["blob"]!["name"]);
    }

    [Fact]
    public async Task Reset_deletes_the_content_and_reseeds_in_development_and_is_refused_elsewhere()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        (await cli.RunAsync("seed")).Ok();
        var extra = (string)(await cli.RunAsync("create", "author", "name=Temporary")).Ok().Data!["entry"]!["id"]!;
        var unconfirmed = await cli.RunAsync("reset");
        Assert.Equal(6, unconfirmed.Exit);
        var reset = (await cli.RunAsync("reset", "--confirm", (string)unconfirmed.Problem["details"]!["confirmToken"]!)).Ok();
        Assert.True((long)reset.Data!["reset"]!["entries"]! > 10);
        Assert.Equal(2, (await cli.RunAsync("get", extra)).Exit);
        var page = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes", TestContext.Current.CancellationToken))!;
        Assert.Equal("Layering for autumn hikes", (string?)page["entry"]!["fields"]!["heading"]);

        await using var staging = await SampleHost.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "staging", ["Aronia:Authoring:DevelopmentToken"] = null, ["Aronia:Access:Grants:ops@example.com:Roles:0"] = "admin",
        });
        using var other = new CliSession(staging);
        // A user of staging (the local developer's tokens sign in only in development).
        var access = staging.Services.GetRequiredService<Aronia.Operations.Access.AccessOptions>();
        other.Variables["ARONIA_TOKEN"] = (await staging.Executor.ExecuteAsync(new Aronia.Operations.Tokens.CreateToken { Name = "Staging admin" },
            new Aronia.Operations.ExecutionOptions(Aronia.Operations.Actor.ForUser("ops@example.com", access, ["*"])), TestContext.Current.CancellationToken)).Secret!;
        var refused = await other.RunAsync("op", "system.reset", "--dry-run");
        Assert.Equal(3, refused.Exit);
        Assert.Equal("environmentPolicy", (string?)refused.Problem["reason"]);
    }

    [Fact]
    public async Task Seed_replaces_the_failed_runs_untouched_changeset_after_the_plan_is_corrected()
    {
        await using var host = await SampleHost.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Plans:DryRunStepLimit"] = "1",
            ["Aronia:Plans:ChunkSize"] = "1",
            ["Aronia:Roles"] = "web,worker",
        });
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var seedFolder = Directory.CreateDirectory(Path.Combine(cli.Home, "seed")).FullName;
        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"),
            """{ "environments": { "local": { "url": "http://localhost" } }, "seed": "seed/plan.yaml" }""");
        var seed = Path.Combine(seedFolder, "plan.yaml");
        string Plan(bool corrected) => $$"""
            version: 1
            namespace: 6f1c2a52-5d0e-4c55-9a43-1f0e7a2b9c11
            publish: true
            steps:
              - create: author
                key: a0
                fields: { name: Author 0 }
              - create: author
                key: a1
                fields: { name: Author 1{{(corrected ? string.Empty : ", noSuchField: 1")}} }
            """;
        File.WriteAllText(seed, Plan(false));

        using var stopping = new CancellationTokenSource();
        var processor = host.Services.GetRequiredService<Aronia.Plans.RunProcessor>();
        var working = Task.Run(async () =>
        {
            while (!stopping.IsCancellationRequested)
            {
                await processor.RunPendingAsync(TestContext.Current.CancellationToken);
                try
                {
                    await Task.Delay(5, stopping.Token);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }, TestContext.Current.CancellationToken);
        try
        {
            var broken = await cli.RunAsync("seed", "--json");
            Assert.NotEqual(0, broken.Exit);
            Assert.Equal("unknownField", (string?)broken.Problem["reason"]);
            Assert.Contains("Step 1 (create 'a1')", (string?)broken.Problem["message"], StringComparison.Ordinal);
            var failedChangeset = Assert.Single((await host.ExecuteAsync(new Operations.Changesets.ListChangesets { Limit = 100 })).Items);
            Assert.Equal("open", failedChangeset.State);
            Assert.Equal("Plan", failedChangeset.Title);
            Assert.Single((await host.ExecuteAsync(new Operations.Changesets.GetChangeset { Changeset = failedChangeset.Id })).Entries);

            File.WriteAllText(seed, Plan(true));
            var fixedRun = (await cli.RunAsync("seed", "--json")).Ok();
            Assert.True((bool)fixedRun.Data!["published"]!);
            Assert.Equal("abandoned", (await host.ExecuteAsync(new Operations.Changesets.GetChangeset { Changeset = failedChangeset.Id })).State);
            var finished = await host.ExecuteAsync(new Operations.Changesets.ListChangesets { Finished = true, Limit = 100 });
            var published = Assert.Single(finished.Items, c => c.State == "published");
            Assert.Equal("Plan", published.Title);
            Assert.Equal(2, (await host.ExecuteAsync(new Operations.Changesets.GetChangeset { Changeset = published.Id })).Entries.Count);
        }
        finally
        {
            await stopping.CancelAsync();
            await working;
        }
    }

    [Fact]
    public async Task Reset_on_a_test_host_confirms_with_the_dry_runs_token_and_reseeds()
    {
        await using var host = await SampleHost.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "test", ["Aronia:Authoring:DevelopmentToken"] = null, ["Aronia:Access:Grants:ops@example.com:Roles:0"] = "admin",
        });
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        var access = host.Services.GetRequiredService<Aronia.Operations.Access.AccessOptions>();
        cli.Variables["ARONIA_TOKEN"] = (await host.Executor.ExecuteAsync(new Aronia.Operations.Tokens.CreateToken { Name = "Test admin" },
            new Aronia.Operations.ExecutionOptions(Aronia.Operations.Actor.ForUser("ops@example.com", access, ["*"])), TestContext.Current.CancellationToken)).Secret!;
        (await cli.RunAsync("seed")).Ok();
        var extra = (string)(await cli.RunAsync("create", "author", "name=Temporary")).Ok().Data!["entry"]!["id"]!;

        var unconfirmed = await cli.RunAsync("reset");
        Assert.Equal(6, unconfirmed.Exit);
        Assert.Equal("confirmTokenRequired", (string?)unconfirmed.Problem["reason"]);
        var reset = (await cli.RunAsync("reset", "--confirm", (string)unconfirmed.Problem["details"]!["confirmToken"]!)).Ok();
        Assert.True((long)reset.Data!["reset"]!["entries"]! > 10);
        Assert.Equal(2, (await cli.RunAsync("get", extra)).Exit);
        var page = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes", TestContext.Current.CancellationToken))!;
        Assert.Equal("Layering for autumn hikes", (string?)page["entry"]!["fields"]!["heading"]);
    }

    [Fact]
    public async Task Reset_checks_the_seed_as_empty_and_works_after_a_seed_entry_was_deleted()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        (await cli.RunAsync("seed")).Ok();
        var deleted = Aronia.Plans.DeterministicId.Create(Guid.Parse("3d7c1f0e-5b2a-4c8d-9e6f-a1b2c3d4e5f6"), "autumn-layering");
        await host.ExecuteAsync(new Operations.Entries.DeleteEntry { Entry = new Aronia.Content.EntryRef(deleted) });

        cli.Requests.Clear();
        var unconfirmed = await cli.RunAsync("reset");
        Assert.Equal(6, unconfirmed.Exit);
        var requests = cli.Requests.ToArray();
        var check = Array.FindIndex(requests, r => r.Contains("plans/check", StringComparison.Ordinal));
        var resetCall = Array.FindIndex(requests, r => r.Contains("system/reset", StringComparison.Ordinal));
        Assert.True(check >= 0, string.Join("\n", requests));
        Assert.True(resetCall > check, string.Join("\n", requests));

        var reset = (await cli.RunAsync("reset", "--confirm", (string)unconfirmed.Problem["details"]!["confirmToken"]!)).Ok();
        Assert.True((long)reset.Data!["reset"]!["entries"]! > 10);
        var page = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes", TestContext.Current.CancellationToken))!;
        Assert.Equal("Layering for autumn hikes", (string?)page["entry"]!["fields"]!["heading"]);
    }

    [Theory]
    [InlineData("missing", false, 1)]
    [InlineData("missing", true, 1)]
    [InlineData("yaml", false, 1)]
    [InlineData("yaml", true, 1)]
    [InlineData("file", false, 1)]
    [InlineData("file", true, 1)]
    [InlineData("field", false, 5)]
    [InlineData("field", true, 5)]
    public async Task Reset_refuses_a_seed_it_cannot_read_or_check_and_deletes_nothing(string problem, bool dryRun, int expectedExit)
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        (await cli.RunAsync("seed")).Ok();

        string? confirm = null;
        if (!dryRun)
        {
            // A token from a system.reset dry run with the valid sample seed, so only the broken seed check can stop the confirmed reset.
            var prepared = await cli.RunAsync("reset", "--json");
            Assert.Equal(6, prepared.Exit);
            confirm = (string?)prepared.Problem["details"]!["confirmToken"];
            Assert.NotNull(confirm);
        }
        var before = await EntryIdsAsync(host);
        Assert.NotEmpty(before);

        var plan = problem switch
        {
            "missing" => null,
            "yaml" => "version: 1\nsteps: [\n",
            "file" => """
                version: 1
                namespace: 3d7c1f0e-5b2a-4c8d-9e6f-a1b2c3d4e5f6
                publish: false
                steps:
                  - create: landingPage
                    key: page
                    site: main
                    fields:
                      slug: page
                      heading: Page
                      body: { $markdown: "@texts/missing.md" }
                """,
            _ => """
                version: 1
                namespace: 3d7c1f0e-5b2a-4c8d-9e6f-a1b2c3d4e5f6
                publish: false
                steps:
                  - create: author
                    key: kari
                    fields:
                      name: Kari
                      nope: 1
                """,
        };
        cli.WorkingDirectory = SeedProject(cli, plan);
        cli.Requests.Clear();

        var run = dryRun
            ? await cli.RunAsync("reset", "--dry-run", "--json")
            : await cli.RunAsync("reset", "--confirm", confirm!, "--json");

        Assert.Equal(expectedExit, run.Exit);
        Assert.Equal(before, await EntryIdsAsync(host));
        var message = (string?)run.Problem["message"] ?? "";
        Assert.Contains("Nothing was deleted", message, StringComparison.Ordinal);
        Assert.Contains("--no-seed", message, StringComparison.Ordinal);
        Assert.Equal(1, message.Split("--no-seed").Length - 1);
        if (problem == "field")
        {
            Assert.Equal("validation", (string?)run.Problem["code"]);
            Assert.Equal("planInvalid", (string?)run.Problem["reason"]);
            Assert.Contains("can't be applied to an empty database", message, StringComparison.Ordinal);
            Assert.Contains("/steps/0/fields/nope", message, StringComparison.Ordinal);
            Assert.False((bool?)run.Problem["details"]!["check"]!["valid"] ?? true);
        }
        Assert.DoesNotContain(cli.Requests, r => r.Contains("system/reset", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reset_dry_run_keeps_its_fields_and_adds_the_seed_check()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        (await cli.RunAsync("seed")).Ok();

        cli.Requests.Clear();
        var dry = (await cli.RunAsync("reset", "--dry-run", "--json")).Ok();
        Assert.True((long)dry.Data!["entries"]! > 10);
        Assert.True((bool)dry.Data["dryRun"]!);
        Assert.True((bool)dry.Data["seed"]!["valid"]!);
        Assert.Equal(0, (int?)dry.Data["seed"]!["problemCount"]);
        Assert.NotNull((string?)dry.Envelope["meta"]!["confirmToken"]);
        var requests = cli.Requests.ToArray();
        var check = Array.FindIndex(requests, r => r.Contains("plans/check", StringComparison.Ordinal));
        var resetCall = Array.FindIndex(requests, r => r.Contains("system/reset", StringComparison.Ordinal));
        Assert.True(check >= 0 && resetCall > check, string.Join("\n", requests));
        var notChecked = dry.Data["seed"]!["notChecked"]!.AsArray().Select(n => (string)n!).ToList();
        Assert.Contains(notChecked, n => n.Contains("between the plan's own entries", StringComparison.Ordinal));
        Assert.DoesNotContain(notChecked, n => n.Contains("stored fields", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reset_no_seed_works_with_a_broken_seed()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        (await cli.RunAsync("seed")).Ok();
        cli.WorkingDirectory = SeedProject(cli, "version: 1\nsteps: [\n");

        cli.Requests.Clear();
        var dry = (await cli.RunAsync("reset", "--no-seed", "--dry-run", "--json")).Ok();
        Assert.True((long)dry.Data!["entries"]! > 10);
        Assert.DoesNotContain(cli.Requests, r => r.Contains("plans/check", StringComparison.Ordinal));
        Assert.True((await host.ExecuteAsync(new Operations.HasEntries())).HasEntries);

        var unconfirmed = await cli.RunAsync("reset", "--no-seed", "--json");
        Assert.Equal(6, unconfirmed.Exit);
        var reset = (await cli.RunAsync("reset", "--no-seed", "--confirm", (string)unconfirmed.Problem["details"]!["confirmToken"]!, "--json")).Ok();
        Assert.True((long)reset.Data!["entries"]! > 10);
        Assert.False((await host.ExecuteAsync(new Operations.HasEntries())).HasEntries);
    }

    [Fact]
    public async Task Reset_warns_when_the_seed_is_too_large_to_check_and_goes_on()
    {
        await using var host = await SampleHost.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:CheckStepLimit"] = "2" });
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        (await cli.RunAsync("create", "author", "name=Keep")).Ok();
        cli.WorkingDirectory = SeedProject(cli, """
            version: 1
            namespace: 0f1e2d3c-4b5a-4968-8776-655443322110
            publish: false
            steps:
              - create: author
                key: a0
                fields: { name: Author 0 }
              - create: author
                key: a1
                fields: { name: Author 1 }
              - create: author
                key: a2
                fields: { name: Author 2 }
            """);

        var dry = (await cli.RunAsync("reset", "--dry-run", "--json")).Ok();
        var warning = (string)Assert.Single(dry.Envelope["meta"]!["warnings"]!.AsArray())!;
        Assert.Contains("tooComplex", warning, StringComparison.Ordinal);
        Assert.True((long)dry.Data!["entries"]! >= 1);
        Assert.Null(dry.Data["seed"]);
        Assert.True((await host.ExecuteAsync(new Operations.HasEntries())).HasEntries);

        var unconfirmed = await cli.RunAsync("reset", "--json");
        Assert.Equal(6, unconfirmed.Exit);
        var reset = (await cli.RunAsync("reset", "--confirm", (string)unconfirmed.Problem["details"]!["confirmToken"]!, "--json")).Ok();
        Assert.Contains("tooComplex", reset.Envelope["meta"]!["warnings"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(["created", "created", "created"], reset.Data!["seed"]!["steps"]!.AsArray().Select(s => (string?)s!["outcome"]));
    }

    [Fact]
    public async Task Reset_refuses_a_seed_that_uses_keys_only_stored_entries_define()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = SeedProject(cli, """
            version: 1
            namespace: 2b4d6f80-1a3c-4e5f-9b7d-8f0a1b2c3d4e
            publish: true
            steps:
              - create: author
                key: writer
                fields: { name: Writer }
            """);
        cli.WorkingDirectory = project;
        (await cli.RunAsync("seed")).Ok();
        var prepared = (await cli.RunAsync("reset", "--dry-run", "--json")).Ok();
        var confirm = (string)prepared.Envelope["meta"]!["confirmToken"]!;
        File.WriteAllText(Path.Combine(project, "seed", "plan.yaml"), """
            version: 1
            namespace: 2b4d6f80-1a3c-4e5f-9b7d-8f0a1b2c3d4e
            publish: false
            steps:
              - create: article
                key: post
                site: main
                locale: en
                fields:
                  slug: post
                  heading: Post
                  publishedOn: 2026-01-01
                  author: { $key: writer }
            """);
        var before = await EntryIdsAsync(host);

        foreach (var args in new[]
        {
            new[] { "reset", "--dry-run", "--json" },
            new[] { "reset", "--confirm", confirm, "--json" },
        })
        {
            cli.Requests.Clear();
            var run = await cli.RunAsync(args);
            Assert.Equal(5, run.Exit);
            Assert.Equal("validation", (string?)run.Problem["code"]);
            Assert.Equal("planInvalid", (string?)run.Problem["reason"]);
            var message = (string?)run.Problem["message"] ?? "";
            Assert.Contains("can't be applied to an empty database", message, StringComparison.Ordinal);
            Assert.Contains("Nothing was deleted", message, StringComparison.Ordinal);
            Assert.Contains("writer", message, StringComparison.Ordinal);
            Assert.Equal(1, message.Split("--no-seed").Length - 1);
            Assert.False((bool?)run.Problem["details"]!["check"]!["valid"] ?? true);
            Assert.DoesNotContain(cli.Requests, r => r.Contains("system/reset", StringComparison.Ordinal));
            Assert.Equal(before, await EntryIdsAsync(host));
        }
        Assert.True((await host.ExecuteAsync(new Operations.HasEntries())).HasEntries);
    }

    [Fact]
    public async Task Reset_says_the_content_was_deleted_when_applying_the_seed_fails_afterwards()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        (await cli.RunAsync("seed")).Ok();
        var prepared = (await cli.RunAsync("reset", "--no-seed", "--dry-run", "--json")).Ok();
        var token = (string)prepared.Envelope["meta"]!["confirmToken"]!;
        cli.WrapHandler = inner => new FailOperationHandler(inner, "/plans/apply");

        var failed = await cli.RunAsync("reset", "--confirm", token, "--json");

        Assert.Equal("unavailable", (string?)failed.Problem["code"]);
        var message = (string)failed.Problem["message"]!;
        Assert.Contains("content was deleted", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("aronia seed", (string?)failed.Problem["hint"], StringComparison.Ordinal);
        Assert.Equal("aronia seed", (string?)failed.Problem["fix"]!["command"]);
        Assert.False((await host.ExecuteAsync(new Operations.HasEntries())).HasEntries);
    }

    [Fact]
    public async Task Reset_by_an_agent_with_a_publishing_seed_says_the_content_was_deleted_when_plans_apply_asks_for_confirmation()
    {
        await using var host = await SampleHost.StartAsync();
        using (var setup = new CliSession(host, Repo.PathOf("samples")))
        {
            await setup.LoginAsync();
            (await setup.RunAsync("seed")).Ok();
        }
        using var cli = new CliSession(host, Repo.PathOf("samples"), agent: true);
        await cli.LoginAsync(agent: true);

        var unconfirmed = await cli.RunAsync("reset", "--json");
        Assert.Equal(6, unconfirmed.Exit);
        var failed = await cli.RunAsync("reset", "--confirm", (string)unconfirmed.Problem["details"]!["confirmToken"]!, "--json");

        Assert.Equal(6, failed.Exit);
        Assert.Equal("confirmTokenRequired", (string?)failed.Problem["reason"]);
        var message = (string)failed.Problem["message"]!;
        Assert.Contains("content was deleted", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("aronia seed", (string?)failed.Problem["hint"], StringComparison.Ordinal);
        Assert.Equal("aronia seed", (string?)failed.Problem["fix"]!["command"]);
        Assert.False((await host.ExecuteAsync(new Operations.HasEntries())).HasEntries);
    }

    private static async Task<string[]> EntryIdsAsync(Aronia.Testing.AroniaTestHost host) =>
        [.. (await host.ExecuteAsync(new Operations.Entries.FindEntries { Limit = 100 })).Items.Select(i => i.Id.ToString()).Order()];

    private static string SeedProject(CliSession cli, string? plan)
    {
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "project-" + Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(folder, "aronia.json"), """{ "environments": { "local": { "url": "http://localhost:5180" } } }""");
        var seed = Directory.CreateDirectory(Path.Combine(folder, "seed")).FullName;
        if (plan is not null)
        {
            File.WriteAllText(Path.Combine(seed, "plan.yaml"), plan);
        }
        return folder;
    }

    private sealed class FailOperationHandler(HttpMessageHandler inner, string pathEnd) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.RequestUri?.AbsolutePath.EndsWith(pathEnd, StringComparison.Ordinal) == true
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("""{ "code": "unavailable", "reason": "hostUnavailable", "detail": "The host is busy." }""", System.Text.Encoding.UTF8, "application/problem+json"),
                })
                : base.SendAsync(request, cancellationToken);
    }
}
