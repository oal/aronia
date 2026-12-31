using System.Text.Json.Nodes;

namespace Aronia.Cli.IntegrationTests;

/// <summary><c>aronia apply --check</c>: checks a plan file without uploading, writing or confirming.</summary>
public sealed class PlanCheckCommandTests
{
    [Fact]
    public async Task A_value_of_the_wrong_type_in_a_plan_file_is_refused_with_a_pointer_to_it()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var plan = Path.Combine(cli.Home, "plan.yaml");
        foreach (var (step, pointer) in new[]
        {
            ("set: 5", "/steps/0/set"),
            ("set: { id: true }", "/steps/0/set/id"),
            ("move: { $key: [a] }", "/steps/0/move/$key"),
            ("move: a\n    parent: { path: 5 }", "/steps/0/parent/path"),
            ("move: a\n    parent: { path: /en, locale: {} }", "/steps/0/parent/locale"),
            ("move: a\n    after: [a]", "/steps/0/after"),
            ("move: a\n    before: { id: null }", "/steps/0/before/id"),
        })
        {
            File.WriteAllText(plan, $"version: 1\nsteps:\n  - {step}\n");
            var applied = await cli.RunAsync("apply", plan, "--json");
            Assert.NotEqual(0, applied.Exit);
            Assert.Equal("badInput", (string?)applied.Problem["reason"]);
            Assert.Equal("/plan" + pointer, (string?)applied.Problem["details"]!["errors"]![0]!["pointer"]);

            var check = await cli.RunAsync("apply", plan, "--check", "--json");
            Assert.Equal(5, check.Exit);
            Assert.Contains(check.Data!["problems"]!.AsArray(), p => (string?)p!["path"] == pointer);
        }
    }

    [Fact]
    public async Task Check_reports_a_good_plan_and_writes_or_uploads_nothing()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var plan = Path.Combine(cli.Home, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 0d6c2b1a-3e4f-4a5b-8c7d-9e0f1a2b3c4d
            changeset: { title: Authors }
            publish: true
            steps:
              - create: author
                key: kari
                fields:
                  name: Kari Nordmann
            """);
        var run = (await cli.RunAsync("apply", plan, "--check", "--json")).Ok();
        Assert.True((bool)run.Data!["valid"]!);
        Assert.Equal(0, (int?)run.Data["problemCount"]);
        Assert.Contains(run.Data["notChecked"]!.AsArray(), n => ((string)n!).Contains("routes", StringComparison.Ordinal));
        Assert.Contains(cli.Requests, r => r.Contains("plans/check", StringComparison.Ordinal));
        Assert.DoesNotContain(cli.Requests, r => r.Contains("plans/apply", StringComparison.Ordinal));
        Assert.DoesNotContain(cli.Requests, r => r.Contains("uploads", StringComparison.Ordinal));
        Assert.Empty((await host.ExecuteAsync(new Operations.Changesets.ListChangesets { Limit = 100 })).Items);

        var text = (await cli.RunAsync("apply", plan, "--check", "--text")).Ok();
        Assert.Contains("valid", text.Out, StringComparison.Ordinal);
        Assert.Contains("not checked:", text.Out, StringComparison.Ordinal);
        Assert.Contains("routes", text.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_sample_seed_passes_the_check()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        var run = await cli.RunAsync("apply", Repo.PathOf("samples", "seed", "plan.yaml"), "--check", "--json");
        var data = run.Data;
        Assert.True(run.Exit == 0, $"exit {run.Exit}: {(data is null ? run.Problem.ToJsonString() : data.ToJsonString())[..Math.Min(2000, (data is null ? run.Problem.ToJsonString() : data.ToJsonString()).Length)]}");
        Assert.True((bool)data!["valid"]!);
        Assert.Equal(0, (int)data["problemCount"]!);
    }

    [Fact]
    public async Task Check_exits_five_with_every_problem_and_prints_what_was_not_checked()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var plan = Path.Combine(cli.Home, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 0d6c2b1a-3e4f-4a5b-8c7d-9e0f1a2b3c4d
            steps:
              - create: author
                key: kari
                fields:
                  nope: Kari Nordmann
              - create: nope
                key: x
            """);
        var json = await cli.RunAsync("apply", plan, "--check", "--json");
        Assert.Equal(5, json.Exit);
        Assert.True((bool)json.Envelope["ok"]!);
        Assert.False((bool)json.Data!["valid"]!);
        var problems = json.Data["problems"]!.AsArray();
        Assert.Contains(problems, p => (string?)p!["path"] == "/steps/0/fields/nope");
        Assert.Contains(problems, p => (string?)p!["reason"] == "unknownType");
        Assert.Contains(json.Data["notChecked"]!.AsArray(), n => ((string)n!).Contains("uniqueness", StringComparison.Ordinal));

        var text = await cli.RunAsync("apply", plan, "--check", "--text");
        Assert.Equal(5, text.Exit);
        Assert.Contains($"{json.Data["problemCount"]} problems", text.Out, StringComparison.Ordinal);
        Assert.Contains("/steps/0/fields/nope", text.Out, StringComparison.Ordinal);
        Assert.Contains("not checked:", text.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_refuses_conflicting_options_and_reports_missing_files_before_uploading()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var plan = Path.Combine(cli.Home, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 0d6c2b1a-3e4f-4a5b-8c7d-9e0f1a2b3c4d
            steps:
              - create: image
                key: photo
                locale: en
                fields:
                  blob: { $blob: "@files/missing.jpg" }
            """);
        var conflict = await cli.RunAsync("apply", plan, "--check", "--dry-run", "--json");
        Assert.NotEqual(0, conflict.Exit);
        Assert.Contains("--check can't be combined with --dry-run", (string?)conflict.Problem["message"], StringComparison.Ordinal);
        var conflictConfirm = await cli.RunAsync("apply", plan, "--check", "--confirm", "token", "--json");
        Assert.NotEqual(0, conflictConfirm.Exit);
        Assert.Contains("--check can't be combined with --confirm", (string?)conflictConfirm.Problem["message"], StringComparison.Ordinal);
        var conflictKey = await cli.RunAsync("apply", plan, "--check", "--idempotency-key", "again", "--json");
        Assert.NotEqual(0, conflictKey.Exit);
        Assert.Contains("--check can't be combined with --idempotency-key", (string?)conflictKey.Problem["message"], StringComparison.Ordinal);
        var conflictWait = await cli.RunAsync("apply", plan, "--check", "--no-wait", "--json");
        Assert.NotEqual(0, conflictWait.Exit);
        Assert.Contains("--check can't be combined with --no-wait", (string?)conflictWait.Problem["message"], StringComparison.Ordinal);
        var conflictSkip = await cli.RunAsync("apply", plan, "--check", "--skip-refused-files", "--json");
        Assert.NotEqual(0, conflictSkip.Exit);
        Assert.Contains("--check can't be combined with --skip-refused-files", (string?)conflictSkip.Problem["message"], StringComparison.Ordinal);

        cli.Requests.Clear();
        var missing = await cli.RunAsync("apply", plan, "--check", "--json");
        Assert.Equal(1, missing.Exit);
        Assert.Contains("doesn't exist", (string?)missing.Problem["message"], StringComparison.Ordinal);
        Assert.DoesNotContain(cli.Requests, r => r.Contains("plans/check", StringComparison.Ordinal));
        Assert.DoesNotContain(cli.Requests, r => r.Contains("uploads", StringComparison.Ordinal));
        Assert.DoesNotContain(cli.Requests, r => r.Contains("plans/apply", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Check_lists_publishing_warnings_and_exits_zero_for_a_non_publishing_plan()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var plan = Path.Combine(cli.Home, "draft.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 0d6c2b1a-3e4f-4a5b-8c7d-9e0f1a2b3c4d
            publish: false
            steps:
              - create: author
                key: kari
                fields: { }
            """);
        var json = await cli.RunAsync("apply", plan, "--check", "--json");
        Assert.Equal(0, json.Exit);
        Assert.True((bool)json.Data!["valid"]!);
        Assert.Equal(0, (int?)json.Data["problemCount"]);
        Assert.Equal(1, (int?)json.Data["warningCount"]);
        Assert.Empty(json.Data["problems"]!.AsArray());
        Assert.Equal("requiredMissing", (string?)json.Data["warnings"]![0]!["reason"]);

        var text = await cli.RunAsync("apply", plan, "--check", "--text");
        Assert.Equal(0, text.Exit);
        Assert.Contains("valid", text.Out, StringComparison.Ordinal);
        Assert.Contains("publishing warning", text.Out, StringComparison.Ordinal);
        Assert.Contains("required", text.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_sample_seed_passes_the_empty_check()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        var run = await cli.RunAsync("apply", Repo.PathOf("samples", "seed", "plan.yaml"), "--check", "--empty", "--json");
        var data = run.Data;
        Assert.True(run.Exit == 0, $"exit {run.Exit}: {(data is null ? run.Problem.ToJsonString() : data.ToJsonString())[..Math.Min(2000, (data is null ? run.Problem.ToJsonString() : data.ToJsonString()).Length)]}");
        Assert.True((bool)data!["valid"]!);
        Assert.Equal(0, (int)data["problemCount"]!);
        Assert.Empty(data["unresolvedKeys"]!.AsArray());
        var notChecked = data["notChecked"]!.AsArray().Select(n => (string)n!).ToList();
        Assert.Contains(notChecked, n => n.Contains("between the plan's own entries", StringComparison.Ordinal));
        Assert.DoesNotContain(notChecked, n => n.Contains("stored fields", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Empty_check_passes_after_a_seed_entry_was_deleted_while_the_normal_check_fails()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        (await cli.RunAsync("seed")).Ok();
        var deleted = Aronia.Plans.DeterministicId.Create(Guid.Parse("3d7c1f0e-5b2a-4c8d-9e6f-a1b2c3d4e5f6"), "autumn-layering");
        await host.ExecuteAsync(new Operations.Entries.DeleteEntry { Entry = new Aronia.Content.EntryRef(deleted) });
        var plan = Repo.PathOf("samples", "seed", "plan.yaml");
        var normal = await cli.RunAsync("apply", plan, "--check", "--json");
        Assert.Equal(5, normal.Exit);
        Assert.False((bool)normal.Data!["valid"]!);
        var empty = await cli.RunAsync("apply", plan, "--check", "--empty", "--json");
        Assert.True(empty.Exit == 0, $"exit {empty.Exit}: {(empty.Data is null ? empty.Problem.ToJsonString() : empty.Data.ToJsonString())[..Math.Min(2000, (empty.Data is null ? empty.Problem.ToJsonString() : empty.Data.ToJsonString()).Length)]}");
        Assert.True((bool)empty.Data!["valid"]!);
        Assert.Equal(0, (int)empty.Data["problemCount"]!);
    }

    [Fact]
    public async Task Empty_without_check_is_a_usage_error()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        cli.Requests.Clear();
        var run = await cli.RunAsync("apply", Repo.PathOf("samples", "seed", "plan.yaml"), "--empty", "--json");
        Assert.NotEqual(0, run.Exit);
        Assert.Contains("--empty needs --check", (string?)run.Problem["message"], StringComparison.Ordinal);
        Assert.DoesNotContain(cli.Requests, r => r.Contains("plans/check", StringComparison.Ordinal));
    }

}
