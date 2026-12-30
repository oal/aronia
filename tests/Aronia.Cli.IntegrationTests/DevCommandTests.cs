using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Commands;
using Aronia.Cli.Config;
using Aronia.Cli.Host;
using Aronia.Cli.Output;
using Aronia.Cli.Skill;
using Aronia.Testing;

namespace Aronia.Cli.IntegrationTests;

/// <summary>The parts of <c>aronia dev</c> that talk to the host: the seed and keeping the repository's skill current.</summary>
public sealed class DevCommandTests
{
    [Fact]
    public async Task A_seed_that_fails_is_printed_and_dev_goes_on()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        var plan = Path.Combine(cli.Home, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 6f1c2a52-5d0e-4c55-9a43-1f0e7a2b9c11
            steps:
              - create: author
                key: ada
                fields: { name: Ada, noSuchField: 1 }
            """);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var context = cli.CreateContext(stdout, stderr);

        var applied = await DevCommand.SeedAsync(context, CliOutput.Log(context), "http://localhost", AroniaTestHost.DevelopmentToken, plan,
            noSeed: false, TestContext.Current.CancellationToken);

        Assert.False(applied);
        Assert.Contains("Seed: plan.yaml failed: ", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("noSuchField", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("fix the plan and run aronia seed", stderr.ToString(), StringComparison.Ordinal);
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task Dev_seeds_an_empty_database_and_skips_a_nonempty_one_keeping_the_edit()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var context = cli.CreateContext(stdout, stderr);
        var log = CliOutput.Log(context);
        var plan = Repo.PathOf("samples", "seed", "plan.yaml");

        Assert.True(await DevCommand.SeedAsync(context, log, "http://localhost", AroniaTestHost.DevelopmentToken, plan,
            noSeed: false, TestContext.Current.CancellationToken));
        Assert.Contains("Seed: ", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains(" applied ", stderr.ToString(), StringComparison.Ordinal);

        var root = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/", TestContext.Current.CancellationToken))!;
        var rootId = Guid.Parse((string)root["entry"]!["id"]!);
        await host.ExecuteAsync(new Operations.Entries.UpdateEntry
        {
            Entry = new Aronia.Content.EntryRef(rootId), Target = "shared", Set = new JsonObject { ["heading"] = "Edited locally" },
        });
        await host.PublishAsync(rootId);

        using var secondOut = new StringWriter();
        using var secondErr = new StringWriter();
        var secondContext = cli.CreateContext(secondOut, secondErr);
        Assert.False(await DevCommand.SeedAsync(secondContext, CliOutput.Log(secondContext), "http://localhost", AroniaTestHost.DevelopmentToken, plan,
            noSeed: false, TestContext.Current.CancellationToken));
        Assert.Contains("Seed: skipped", secondErr.ToString(), StringComparison.Ordinal);
        Assert.Contains("the database has entries", secondErr.ToString(), StringComparison.Ordinal);
        Assert.Contains("apply the seed plan with aronia seed", secondErr.ToString(), StringComparison.Ordinal);
        var resolved = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/", TestContext.Current.CancellationToken))!;
        Assert.Equal("Edited locally", (string?)resolved["entry"]!["fields"]!["heading"]);
        Assert.Equal("", secondOut.ToString());
    }

    [Fact]
    public async Task Dev_no_seed_leaves_an_empty_database_empty()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var context = cli.CreateContext(stdout, stderr);

        var applied = await DevCommand.SeedAsync(context, CliOutput.Log(context), "http://localhost", AroniaTestHost.DevelopmentToken,
            Repo.PathOf("samples", "seed", "plan.yaml"), noSeed: true, TestContext.Current.CancellationToken);

        Assert.False(applied);
        Assert.False((await host.ExecuteAsync(new Operations.HasEntries())).HasEntries);
        Assert.Equal("", stderr.ToString());
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task Dev_seeds_again_after_reset()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        var plan = Repo.PathOf("samples", "seed", "plan.yaml");
        using var firstOut = new StringWriter();
        using var firstErr = new StringWriter();
        var firstContext = cli.CreateContext(firstOut, firstErr);
        Assert.True(await DevCommand.SeedAsync(firstContext, CliOutput.Log(firstContext), "http://localhost", AroniaTestHost.DevelopmentToken, plan,
            noSeed: false, TestContext.Current.CancellationToken));

        // A reset empties the database, so the next start seeds it as on a first start.
        await host.ExecuteAsync(new Operations.ResetContent());
        using var secondOut = new StringWriter();
        using var secondErr = new StringWriter();
        var secondContext = cli.CreateContext(secondOut, secondErr);
        Assert.True(await DevCommand.SeedAsync(secondContext, CliOutput.Log(secondContext), "http://localhost", AroniaTestHost.DevelopmentToken, plan,
            noSeed: false, TestContext.Current.CancellationToken));
        var seeded = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/", TestContext.Current.CancellationToken))!;
        Assert.Equal("Halvard Outdoor", (string?)seeded["entry"]!["fields"]!["heading"]);
    }

    [Fact]
    public async Task Dev_says_nothing_was_seeded_when_the_host_is_older_than_the_cli()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        cli.WrapHandler = HostFailures.WithoutOperation("system.hasEntries");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var context = cli.CreateContext(stdout, stderr);

        var applied = await DevCommand.SeedAsync(context, CliOutput.Log(context), "http://localhost", AroniaTestHost.DevelopmentToken,
            Repo.PathOf("samples", "seed", "plan.yaml"), noSeed: false, TestContext.Current.CancellationToken);

        Assert.False(applied);
        var error = stderr.ToString();
        Assert.Contains("nothing was seeded", error, StringComparison.Ordinal);
        Assert.Contains("host is older than the CLI", error, StringComparison.Ordinal);
        Assert.Contains("Update the host's packages", error, StringComparison.Ordinal);
        Assert.DoesNotContain("fix the plan", error, StringComparison.Ordinal);
        Assert.DoesNotContain("run aronia seed", error, StringComparison.Ordinal);
        Assert.False((await host.ExecuteAsync(new Operations.HasEntries())).HasEntries);
        Assert.Equal("", stdout.ToString());
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("unreachable")]
    public async Task Dev_says_nothing_was_seeded_when_the_question_fails(string failure)
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        cli.WrapHandler = failure == "refused"
            ? HostFailures.Refusing("/system/has-entries", HttpStatusCode.Forbidden, "refused", "missingPermission", "The actor may not ask whether the database has entries.")
            : HostFailures.Unreachable("/system/has-entries");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var context = cli.CreateContext(stdout, stderr);

        var applied = await DevCommand.SeedAsync(context, CliOutput.Log(context), "http://localhost", AroniaTestHost.DevelopmentToken,
            Repo.PathOf("samples", "seed", "plan.yaml"), noSeed: false, TestContext.Current.CancellationToken);

        Assert.False(applied);
        var error = stderr.ToString();
        Assert.Contains("nothing was seeded", error, StringComparison.Ordinal);
        Assert.Contains(failure == "refused" ? "may not ask whether the database has entries" : "The host didn't answer.", error, StringComparison.Ordinal);
        Assert.DoesNotContain("fix the plan", error, StringComparison.Ordinal);
        Assert.DoesNotContain("aronia seed", error, StringComparison.Ordinal);
        Assert.False((await host.ExecuteAsync(new Operations.HasEntries())).HasEntries);
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task Dev_prints_the_warnings_it_collects_while_seeding_and_refreshing_the_skill_once()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        (await cli.RunAsync("skill", "install")).Ok();
        var folder = Path.Combine(cli.Home, ".claude", "skills", "aronia");
        var skillPath = Path.Combine(folder, "SKILL.md");
        var referencePath = Path.Combine(folder, "reference.md");
        var current = File.ReadAllText(skillPath);
        var oldReference = File.ReadAllText(referencePath) + "\n## article (removed since)\n";
        File.WriteAllText(referencePath, oldReference);
        File.WriteAllText(skillPath, WithHash(current, oldReference));
        cli.WrapHandler = HostFailures.MetaVersion("999.999.999");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var context = cli.CreateContext(stdout, stderr);
        var log = CliOutput.Log(context);
        var plan = Repo.PathOf("samples", "seed", "plan.yaml");
        Assert.True(await DevCommand.SeedAsync(context, log, "http://localhost", AroniaTestHost.DevelopmentToken, plan,
            noSeed: false, TestContext.Current.CancellationToken));

        var root = AroniaCli.Build(context, () => log);
        var connection = Connection.Open(context, log, "http://localhost", agent: false);
        connection.Client.Token = AroniaTestHost.DevelopmentToken;
        Assert.Equal("stale", await DevCommand.RefreshSkillAsync(context, log, connection, folder, root, TestContext.Current.CancellationToken));

        var warning = "warning: " + Connection.VersionWarning("999.999.999")!;
        Assert.Equal(1, stderr.ToString().Split(warning, StringSplitOptions.None).Length - 1);
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task Dev_prints_a_plan_warning_once_when_codegen_reports_on_the_same_log()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var plan = Path.Combine(cli.Home, "warning-plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c8e
            steps:
              - create: landingPage
                key: page
                site: main
                fields:
                  slug: warning-page
                  heading: Warning page
                  body: { $html: "<p>ok <span>inside</span></p>" }
            """);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var context = cli.CreateContext(stdout, stderr);
        var log = CliOutput.Log(context);
        Assert.True(await DevCommand.SeedAsync(context, log, "http://localhost", AroniaTestHost.DevelopmentToken, plan,
            noSeed: false, TestContext.Current.CancellationToken));
        Assert.Contains("element span", stderr.ToString(), StringComparison.Ordinal);

        var target = Path.Combine(cli.Home, "aronia.gen.ts");
        var manifest = Repo.PathOf("samples", "Example.Model", "aronia.schema.json");
        var exit = await Codegen.CodegenCommand.RunAsync(context, log,
            new Codegen.CodegenCommand.CodegenOptions(manifest, null, target, Watch: false, Check: false), TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Equal(1, stderr.ToString().Split("element span", StringSplitOptions.None).Length - 1);
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task Dev_rewrites_a_stale_unedited_skill_and_only_warns_about_an_edited_one()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        (await cli.RunAsync("skill", "install")).Ok();
        var folder = Path.Combine(cli.Home, ".claude", "skills", "aronia");
        var skillPath = Path.Combine(folder, "SKILL.md");
        var referencePath = Path.Combine(folder, "reference.md");
        var current = File.ReadAllText(skillPath);

        // A skill generated from an older model: its files differ from today's, and its recorded hash still matches them.
        var oldReference = File.ReadAllText(referencePath) + "\n## article (removed since)\n";
        File.WriteAllText(referencePath, oldReference);
        File.WriteAllText(skillPath, WithHash(current, oldReference));
        Assert.Equal("stale", SkillCommands.State(folder, null));

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var context = cli.CreateContext(stdout, stderr);
        var log = CliOutput.Log(context);
        var root = AroniaCli.Build(context, () => log);
        var connection = Connection.Open(context, log, "http://localhost", agent: false);
        connection.Client.Token = AroniaTestHost.DevelopmentToken;

        Assert.Equal("stale", await DevCommand.RefreshSkillAsync(context, log, connection, folder, root, TestContext.Current.CancellationToken));
        Assert.Equal(current, File.ReadAllText(skillPath));
        Assert.Contains("was stale; rewrote it", stderr.ToString(), StringComparison.Ordinal);

        // Edited by hand: kept, with the command that would overwrite it.
        File.WriteAllText(skillPath, current + "\nMy own notes.\n");
        Assert.Equal("edited", await DevCommand.RefreshSkillAsync(context, log, connection, folder, root, TestContext.Current.CancellationToken));
        Assert.EndsWith("My own notes.\n", File.ReadAllText(skillPath), StringComparison.Ordinal);
        Assert.Contains("aronia skill install --force", stderr.ToString(), StringComparison.Ordinal);
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task Skill_install_writes_beside_aronia_json_and_to_the_users_skills_only_when_asked_or_without_a_project()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Path.Combine(cli.Home, "project");
        var user = Path.Combine(cli.Home, "user");
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(user);
        File.Move(Path.Combine(cli.Home, "aronia.json"), Path.Combine(project, "aronia.json"));
        cli.Variables["HOME"] = user;
        static string Skill(string root) => Path.Combine(root, ".claude", "skills", "aronia", "SKILL.md");

        cli.WorkingDirectory = project;
        (await cli.RunAsync("skill", "install")).Ok();
        Assert.True(File.Exists(Skill(project)));
        Assert.False(File.Exists(Skill(user)));

        File.AppendAllText(Skill(project), "\nMy own notes.\n");
        var edited = await cli.RunAsync("skill", "install");
        Assert.Equal(("skillEdited", "aronia skill install --force"), ((string?)edited.Problem["reason"], (string?)edited.Problem["fix"]!["command"]));
        (await cli.RunAsync("skill", "install", "--user")).Ok();
        Assert.True(File.Exists(Skill(user)));

        // Agents prefer the user's copy over the project's: installing and doctor say to remove it, never to refresh it.
        var both = await cli.RunAsync("skill", "install", "--force");
        Assert.Contains("agents read it instead", both.Ok().Envelope["meta"]!["warnings"]!.ToJsonString(), StringComparison.Ordinal);
        var doctor = await cli.RunAsync("doctor");
        Assert.Contains("agents read it instead", doctor.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("skill install --user", doctor.Out, StringComparison.Ordinal);
        Assert.Equal("usage", (string?)(await cli.RunAsync("skill", "install", "--user", "--repo")).Problem["code"]);

        // Without a project there is only the user's folder: --repo says so instead of writing there.
        cli.WorkingDirectory = user;
        File.Delete(Skill(user));
        Assert.Equal("noConfig", (string?)(await cli.RunAsync("skill", "install", "--repo", "--env", "http://localhost")).Problem["reason"]);
        (await cli.RunAsync("skill", "install", "--env", "http://localhost")).Ok();
        Assert.True(File.Exists(Skill(user)));
    }

    [Fact]
    public void Dev_reset_deletes_the_hosts_sqlite_database_and_its_logs_and_keeps_uploads()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-dev-reset-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, ProjectConfig.FileName), """{ "dev": { "host": "Site.Cms" } }""");
            var host = Directory.CreateDirectory(Path.Combine(folder, "Site.Cms")).FullName;
            File.WriteAllText(Path.Combine(host, "appsettings.Development.json"), """
                { "ConnectionStrings": { "aronia": "Data Source=data/aronia.db" } }
                """);
            var data = Directory.CreateDirectory(Path.Combine(host, "data")).FullName;
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                File.WriteAllText(Path.Combine(data, "aronia.db" + suffix), "old");
            }
            var upload = Path.Combine(data, "blobs", "kept.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(upload)!);
            File.WriteAllText(upload, "kept");
            var context = new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = folder };
            var config = ProjectConfig.Load(Path.Combine(folder, ProjectConfig.FileName), context);

            var file = DevCommand.SqliteDatabasePath(context, config);

            Assert.Equal(Path.Combine(data, "aronia.db"), file);
            DevCommand.ResetSqliteFile(CliOutput.Log(context), file);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                Assert.False(File.Exists(Path.Combine(data, "aronia.db" + suffix)));
            }
            Assert.True(File.Exists(upload));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Dev_reset_reads_connectionstrings_aronia_from_appsettings_json_too()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-dev-reset-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, ProjectConfig.FileName), """{ "dev": { "host": "Site.Cms" } }""");
            var host = Directory.CreateDirectory(Path.Combine(folder, "Site.Cms")).FullName;
            File.WriteAllText(Path.Combine(host, "appsettings.json"), """
                { "ConnectionStrings": { "aronia": "Data Source=data/site.db" } }
                """);
            var data = Directory.CreateDirectory(Path.Combine(host, "data")).FullName;
            File.WriteAllText(Path.Combine(data, "site.db"), "old");
            var context = new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = folder };
            var config = ProjectConfig.Load(Path.Combine(folder, ProjectConfig.FileName), context);

            Assert.Equal(Path.Combine(data, "site.db"), DevCommand.SqliteDatabasePath(context, config));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Dev_reset_refuses_a_sqlite_database_outside_the_project_and_names_the_file()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-dev-reset-").FullName;
        var outside = Directory.CreateTempSubdirectory("aronia-dev-outside-").FullName;
        try
        {
            var database = Path.Combine(outside, "outside.db");
            File.WriteAllText(database, "old");
            File.WriteAllText(Path.Combine(folder, ProjectConfig.FileName), """{ "dev": { "host": "Site.Cms" } }""");
            var host = Directory.CreateDirectory(Path.Combine(folder, "Site.Cms")).FullName;
            File.WriteAllText(Path.Combine(host, "appsettings.Development.json"), $$"""
                { "ConnectionStrings": { "aronia": "Data Source={{database}}" } }
                """);
            var context = new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = folder };
            var config = ProjectConfig.Load(Path.Combine(folder, ProjectConfig.FileName), context);

            var problem = Assert.Throws<CliProblemException>(() => DevCommand.SqliteDatabasePath(context, config)).Problem;

            Assert.Equal("badConfig", problem.Reason);
            Assert.Contains(database, problem.Message, StringComparison.Ordinal);
            Assert.Contains("Delete that file", problem.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task Dev_reset_in_a_pipe_and_for_an_agent_stops_with_the_command_and_changes_nothing()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-confirm-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project);
            var pipe = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--no-web", "--no-seed");
            Assert.Equal(6, pipe.Exit);
            var problem = pipe.Envelope["error"]!.AsObject();
            Assert.Equal(("needs_confirmation", "confirmTokenRequired"), ((string?)problem["code"], (string?)problem["reason"]));
            var token = (string?)problem["details"]!["confirmToken"];
            Assert.StartsWith("arc_", token, StringComparison.Ordinal);
            Assert.False((bool?)problem["details"]!["dryRun"]!["counted"]);
            Assert.Equal(12L, (long?)problem["details"]!["dryRun"]!["bytes"]);
            Assert.Equal($"aronia dev --reset --no-web --no-seed --confirm {token}", (string?)problem["fix"]!["command"]);
            Assert.Contains("loses all content, local users, passkeys and API tokens", pipe.Error, StringComparison.Ordinal);
            Assert.Contains($"{database} (12 bytes)", pipe.Error, StringComparison.Ordinal);
            Assert.Equal("old database", File.ReadAllText(database));

            var agent = await RunDevAsync(project, configDir, terminal: true, input: "y\n", agent: true, "dev", "--reset", "--no-web");
            Assert.Equal(6, agent.Exit);
            Assert.Contains("fix:  aronia dev --reset --no-web --confirm arc_", agent.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("Reset the database? [y/N]", agent.Error, StringComparison.Ordinal);
            Assert.Equal("old database", File.ReadAllText(database));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task Dev_reset_fix_command_keeps_options_and_the_token_is_single_use_because_reset_changes_the_state()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-use-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project);
            var first = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--no-web", "--no-seed");
            var fix = (string?)first.Envelope["error"]!["fix"]!["command"];
            Assert.NotNull(fix);
            var args = fix.Split(' ').Skip(1).ToArray();
            Assert.Equal(["dev", "--reset", "--no-web", "--no-seed", "--confirm"], args[..5]);

            // The fix works and resets the file; the host then can't start here (there is no project to watch), which doesn't undo the reset.
            _ = await RunDevAsync(project, configDir, terminal: false, input: "", args);
            Assert.False(File.Exists(database));

            var again = await RunDevAsync(project, configDir, terminal: false, input: "", args);
            Assert.Equal(5, again.Exit);
            Assert.Equal(("conflict", "approvalStale"), ((string?)again.Envelope["error"]!["code"], (string?)again.Envelope["error"]!["reason"]));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task Dev_reset_token_is_refused_after_the_file_changed_for_another_database_and_when_expired()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-token-").FullName;
        var other = Directory.CreateTempSubdirectory("aronia-dev-other-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project);
            var first = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--no-web");
            var token = (string?)first.Envelope["error"]!["details"]!["confirmToken"];
            Assert.NotNull(token);
            File.WriteAllText(database, "changed");
            var changed = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--confirm", token, "--no-web");
            Assert.Equal(5, changed.Exit);
            Assert.Equal(("conflict", "approvalStale"), ((string?)changed.Envelope["error"]!["code"], (string?)changed.Envelope["error"]!["reason"]));
            Assert.Equal("changed", File.ReadAllText(database));

            var second = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--no-web");
            var fresh = (string?)second.Envelope["error"]!["details"]!["confirmToken"];
            Assert.NotNull(fresh);
            var otherDatabase = MakeSqliteProject(other);
            var wrong = await RunDevAsync(other, configDir, terminal: false, input: "", "dev", "--reset", "--confirm", fresh, "--no-web");
            Assert.Equal(1, wrong.Exit);
            Assert.Equal(("usage", "badConfirmToken"), ((string?)wrong.Envelope["error"]!["code"], (string?)wrong.Envelope["error"]!["reason"]));
            Assert.Equal("old database", File.ReadAllText(otherDatabase));

            var facts = await DevReset.ProbeAsync(null, "unused", database, TestContext.Current.CancellationToken);
            var old = DevReset.IssueToken(facts, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - DevReset.LifetimeSeconds - 1);
            var expired = Assert.Throws<CliProblemException>(() => DevReset.ValidateToken(old, facts, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            Assert.Equal(("usage", "badConfirmToken"), (expired.Problem.Code, expired.Problem.Reason));
            Assert.Contains("expired", expired.Problem.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(other, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task Dev_reset_on_a_terminal_asks_with_the_path_and_size_and_declines_or_accepts()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-terminal-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project);
            var declined = await RunDevAsync(project, configDir, terminal: true, input: "n\n", "dev", "--reset", "--no-web");
            Assert.Equal(130, declined.Exit);
            Assert.Contains("error: Not confirmed; nothing changed.", declined.Error, StringComparison.Ordinal);
            Assert.Contains("Reset the database? [y/N]", declined.Error, StringComparison.Ordinal);
            Assert.Contains($"{database} (12 bytes)", declined.Error, StringComparison.Ordinal);
            Assert.Equal("old database", File.ReadAllText(database));

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var yes = Context(project, configDir, terminal: true, input: "y\n", stdout, stderr);
            var facts = await DevReset.ProbeAsync(null, "unused", database, TestContext.Current.CancellationToken);
            Assert.Null(await DevReset.AuthorizeAsync(yes, new CliOutput(yes, OutputFormat.Text), CliOutput.Log(yes), facts, dryRun: false, confirm: null,
                TestContext.Current.CancellationToken));
            Assert.Contains("Reset the database? [y/N]", stderr.ToString(), StringComparison.Ordinal);
            Assert.Contains($"{database} (12 bytes)", stderr.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task Dev_reset_for_a_missing_sqlite_file_says_so_and_still_requires_confirmation()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-missing-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project);
            File.Delete(database);
            var run = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--no-web");
            Assert.Equal(6, run.Exit);
            Assert.Equal(0L, (long?)run.Envelope["error"]!["details"]!["dryRun"]!["bytes"]);
            Assert.Contains($"{database} (0 bytes; the file doesn't exist yet)", run.Error, StringComparison.Ordinal);
            Assert.False(File.Exists(database));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task The_host_is_ours_by_its_dev_run_header_or_by_accepting_this_runs_development_token()
    {
        await using var host = await SampleHost.StartAsync(listen: true);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var address = host.Address!.ToString().TrimEnd('/');
        var ct = TestContext.Current.CancellationToken;

        Assert.True(await DevCommand.AcceptsDevelopmentTokenAsync(http, address, AroniaTestHost.DevelopmentToken, ct));
        // A refused token is not proof that the server is foreign (a project can configure its own token).
        Assert.False(await DevCommand.AcceptsDevelopmentTokenAsync(http, address, "aru_dev_not_this_host", ct));

        await using var ours = new FakeHttpServer { DevRun = "dev_this_run" };
        using (var ready = await http.GetAsync(new Uri($"http://127.0.0.1:{ours.Port}/health/ready"), ct))
        {
            Assert.True(await DevCommand.IsOurHostAsync(ready, http, $"http://127.0.0.1:{ours.Port}", "aru_dev_not_this_host", "dev_this_run", ct));
            Assert.False(await DevCommand.IsOurHostAsync(ready, http, $"http://127.0.0.1:{ours.Port}", "aru_dev_not_this_host", "dev_another_run", ct));
        }

        await using var oldHost = new FakeHttpServer { AcceptedToken = "aru_dev_old_package" };
        using (var ready = await http.GetAsync(new Uri($"http://127.0.0.1:{oldHost.Port}/health/ready"), ct))
        {
            Assert.True(await DevCommand.IsOurHostAsync(ready, http, $"http://127.0.0.1:{oldHost.Port}", "aru_dev_old_package", "dev_this_run", ct));
            Assert.False(await DevCommand.IsOurHostAsync(ready, http, $"http://127.0.0.1:{oldHost.Port}", "aru_dev_not_this_host", "dev_this_run", ct));
        }
    }

    [Fact]
    public async Task A_second_dev_is_refused_while_the_project_lock_is_held_with_or_without_reset()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-lock-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project);
            var lockDirectory = Path.Combine(configDir, "dev-locks");
            using (DevProjectLock.Acquire(project, lockDirectory, null))
            {
                string[][] runs =
                [
                    ["dev", "--no-web", "--no-seed"],
                    ["dev", "--reset", "--no-web"],
                    ["dev", "--reset", "--dry-run", "--no-web"],
                    ["dev", "--reset", "--no-web", "--confirm", "arc_1_0000000000000000_00000000000000000000000000000000"],
                ];
                foreach (var args in runs)
                {
                    var run = await RunDevAsync(project, configDir, terminal: false, input: "", args);
                    Assert.Equal(5, run.Exit);
                    var problem = run.Envelope["error"]!.AsObject();
                    Assert.Equal(("conflict", "devAlreadyRunning"), ((string?)problem["code"], (string?)problem["reason"]));
                    Assert.Contains("already running for this project", (string?)problem["message"], StringComparison.Ordinal);
                    Assert.Contains("Stop it first", (string?)problem["message"], StringComparison.Ordinal);
                    Assert.DoesNotContain("Host: ready", run.Error, StringComparison.Ordinal);
                    Assert.Equal("old database", File.ReadAllText(database));
                }
            }
            // The lock file stays behind, and an unlocked leftover file doesn't refuse the next run.
            var again = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--dry-run", "--no-web");
            Assert.Equal(0, again.Exit);
            Assert.StartsWith("arc_", (string?)again.Envelope["meta"]!["confirmToken"], StringComparison.Ordinal);
            Assert.Equal("old database", File.ReadAllText(database));
            // The locks are under the folder this run was given, not the machine's temporary folder.
            Assert.NotEmpty(Directory.GetFiles(lockDirectory, "aronia-dev-*.lock"));
            Assert.All(Directory.GetFiles(lockDirectory, "aronia-dev-*.lock"), path => Assert.StartsWith(Path.GetFullPath(lockDirectory), path, StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public void The_lock_folder_is_local_application_data_under_aronia_dev_unless_overridden()
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "aronia", "dev");
        var plain = new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = "." };
        Assert.Equal(local, DevLockDirectory.For(plain));
        var chosen = new CliContext
        {
            Out = TextWriter.Null,
            Error = TextWriter.Null,
            IsTerminal = false,
            WorkingDirectory = ".",
            GetEnvironmentVariable = name => name == DevLockDirectory.Variable ? "/somewhere/else" : null,
        };
        Assert.Equal("/somewhere/else", DevLockDirectory.For(chosen));
    }

    [Fact]
    public async Task An_unusable_lock_folder_warns_and_dev_goes_on_with_the_port_check()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-nolock-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var port = FreePort();
            var database = MakeSqliteProject(project, port);
            var lockFile = Path.Combine(configDir, "not-a-folder");
            File.WriteAllText(lockFile, "in the way");
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var context = new CliContext
                {
                    Out = stdout,
                    Error = stderr,
                    IsTerminal = false,
                    IsInteractive = false,
                    In = new StringReader(""),
                    WorkingDirectory = project,
                    ProcessPath = "/usr/local/bin/aronia",
                    GetEnvironmentVariable = name => name switch
                    {
                        "ARONIA_CONFIG_DIR" => configDir,
                        "ARONIA_DEV_LOCK_DIR" => lockFile,
                        "ARONIA_AGENT" => "0",
                        _ => null,
                    },
                };
                var exit = await AroniaCli.RunAsync(["dev", "--reset", "--dry-run", "--no-web"], context, TestContext.Current.CancellationToken);
                Assert.Equal(0, exit);
                Assert.Contains("couldn't use the dev lock", stderr.ToString(), StringComparison.Ordinal);
                Assert.Contains("continuing without the lock", stderr.ToString(), StringComparison.Ordinal);
                Assert.Equal("old database", File.ReadAllText(database));
            }

            using (var listener = new TcpListener(IPAddress.Loopback, port))
            {
                listener.Start();
                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                var context = new CliContext
                {
                    Out = stdout,
                    Error = stderr,
                    IsTerminal = false,
                    IsInteractive = false,
                    In = new StringReader(""),
                    WorkingDirectory = project,
                    ProcessPath = "/usr/local/bin/aronia",
                    GetEnvironmentVariable = name => name switch
                    {
                        "ARONIA_CONFIG_DIR" => configDir,
                        "ARONIA_DEV_LOCK_DIR" => lockFile,
                        "ARONIA_AGENT" => "0",
                        _ => null,
                    },
                };
                var exit = await AroniaCli.RunAsync(["dev", "--reset", "--dry-run", "--no-web"], context, TestContext.Current.CancellationToken);
                Assert.Equal(1, exit);
                var problem = JsonNode.Parse(stdout.ToString().Trim().Split('\n')[^1])!.AsObject()["error"]!.AsObject();
                Assert.Equal(("usage", "portInUse"), ((string?)problem["code"], (string?)problem["reason"]));
                Assert.Contains("couldn't use the dev lock", stderr.ToString(), StringComparison.Ordinal);
                Assert.Equal("old database", File.ReadAllText(database));
            }
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task The_dev_lock_refusal_uses_the_runs_own_command_name()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-command-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            MakeSqliteProject(project);
            var lockDirectory = Path.Combine(configDir, "dev-locks");
            using (DevProjectLock.Acquire(project, lockDirectory, null))
            {
                var run = await RunDevWithCommandAsync(project, configDir, terminal: false, input: "", "npx aronia-cms", "dev", "--no-web", "--no-seed");
                Assert.Equal(5, run.Exit);
                var problem = run.Envelope["error"]!.AsObject();
                Assert.Equal(("conflict", "devAlreadyRunning"), ((string?)problem["code"], (string?)problem["reason"]));
                Assert.Contains("npx aronia-cms dev is already running for this project", (string?)problem["message"], StringComparison.Ordinal);
                Assert.Contains("run npx aronia-cms dev again", (string?)problem["message"], StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    /// <param name="shares">The other program lets others listen beside it (<c>SO_REUSEPORT</c> on Unix), which the host doesn't do.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_port_in_use_is_refused_with_and_without_reset_and_keeps_the_sqlite_database(bool shares)
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-port-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            if (shares && !OperatingSystem.IsWindows())
            {
                listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            }
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var database = MakeSqliteProject(project, port);
            foreach (var args in new[]
            {
                new[] { "dev", "--no-web", "--no-seed" },
                ["dev", "--reset", "--no-web"],
                ["dev", "--reset", "--dry-run", "--no-web"],
            })
            {
                var run = await RunDevAsync(project, configDir, terminal: false, input: "", args);
                Assert.Equal(1, run.Exit);
                var problem = run.Envelope["error"]!.AsObject();
                Assert.Equal(("usage", "portInUse"), ((string?)problem["code"], (string?)problem["reason"]));
                Assert.Contains($"Port {port} is already in use", (string?)problem["message"], StringComparison.Ordinal);
                Assert.Contains("Stop what is using", (string?)problem["hint"], StringComparison.Ordinal);
                Assert.DoesNotContain("Reset:", run.Error, StringComparison.Ordinal);
                Assert.DoesNotContain("Host: ready", run.Error, StringComparison.Ordinal);
                Assert.Equal("old database", File.ReadAllText(database));
            }
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_host_port_taken_between_the_confirmation_and_the_reset_is_refused_and_keeps_the_sqlite_database()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-port-confirm-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var port = FreePort();
            var database = MakeSqliteProject(project, port);
            var first = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--no-web");
            Assert.Equal(6, first.Exit);
            var token = (string?)first.Envelope["error"]!["details"]!["confirmToken"];
            Assert.NotNull(token);
            Assert.Equal("old database", File.ReadAllText(database));

            using (var listener = new TcpListener(IPAddress.Loopback, port))
            {
                listener.Start();
                var run = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--no-web", "--confirm", token);
                Assert.Equal(1, run.Exit);
                var problem = run.Envelope["error"]!.AsObject();
                Assert.Equal(("usage", "portInUse"), ((string?)problem["code"], (string?)problem["reason"]));
                Assert.Equal("old database", File.ReadAllText(database));
            }

            TcpListener? late = null;
            try
            {
                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                var context = Context(project, configDir, terminal: true, new OnReadLine(() =>
                {
                    late = new TcpListener(IPAddress.Loopback, port);
                    late.Start();
                    return "y";
                }), stdout, stderr);
                var exit = await AroniaCli.RunAsync(["dev", "--reset", "--no-web"], context, TestContext.Current.CancellationToken);
                Assert.Equal(1, exit);
                Assert.Contains($"Port {port} is already in use", stderr.ToString(), StringComparison.Ordinal);
                Assert.Contains("usage/portInUse", stderr.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain("Host: ready", stderr.ToString(), StringComparison.Ordinal);
                Assert.Equal("old database", File.ReadAllText(database));
            }
            finally
            {
                late?.Stop();
            }
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_server_answering_200_on_health_ready_isnt_the_host_and_never_reports_ready()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-fake-host-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            await using var server = new FakeHttpServer();
            var database = MakeSqliteProject(project, server.Port);
            foreach (var args in new[]
            {
                new[] { "dev", "--no-web", "--no-seed" },
                ["dev", "--reset", "--no-web"],
            })
            {
                var run = await RunDevAsync(project, configDir, terminal: false, input: "", args);
                Assert.Equal(1, run.Exit);
                var problem = run.Envelope["error"]!.AsObject();
                Assert.Equal(("usage", "portInUse"), ((string?)problem["code"], (string?)problem["reason"]));
                Assert.DoesNotContain("Host: ready", run.Error, StringComparison.Ordinal);
                Assert.DoesNotContain("Host: ready", run.Out, StringComparison.Ordinal);
                Assert.Equal("old database", File.ReadAllText(database));
            }
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task Reset_refuses_a_sqlite_database_whose_lock_is_held_by_another_process()
    {
        var python = FindOnPath("python3") ?? FindOnPath("python");
        Assert.SkipWhen(python is null, "No python3 to hold a SQLite lock from another process.");
        var project = Directory.CreateTempSubdirectory("aronia-dev-sqlite-lock-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project);
            var first = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--no-web");
            Assert.Equal(6, first.Exit);
            var token = (string?)first.Envelope["error"]!["details"]!["confirmToken"];
            Assert.NotNull(token);

            using var holder = new Process
            {
                StartInfo = new ProcessStartInfo(python!)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                },
            };
            holder.StartInfo.ArgumentList.Add("-c");
            holder.StartInfo.ArgumentList.Add("""
                import sqlite3, sys, time
                c = sqlite3.connect(sys.argv[1])
                c.execute("BEGIN IMMEDIATE")
                c.execute("CREATE TABLE IF NOT EXISTS holder (process INTEGER NOT NULL, host TEXT NOT NULL, since TEXT NOT NULL)")
                print("ready", flush=True)
                time.sleep(60)
                """);
            holder.StartInfo.ArgumentList.Add(database + "-lock");
            Assert.True(holder.Start());
            try
            {
                Assert.Equal("ready", await holder.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken));

                var confirmed = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--no-web", "--confirm", token);
                Assert.Equal(5, confirmed.Exit);
                var problem = confirmed.Envelope["error"]!.AsObject();
                Assert.Equal(("conflict", "databaseInUse"), ((string?)problem["code"], (string?)problem["reason"]));
                Assert.Contains(database, (string?)problem["message"], StringComparison.Ordinal);
                Assert.Contains("in use by another process", (string?)problem["message"], StringComparison.Ordinal);
                Assert.Equal("old database", File.ReadAllText(database));

                var dry = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--dry-run", "--no-web");
                Assert.Equal(5, dry.Exit);
                Assert.Equal(("conflict", "databaseInUse"),
                    ((string?)dry.Envelope["error"]!["code"], (string?)dry.Envelope["error"]!["reason"]));
                Assert.Equal("old database", File.ReadAllText(database));
            }
            finally
            {
                try
                {
                    holder.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
                await holder.WaitForExitAsync(TestContext.Current.CancellationToken);
            }
            // Once the holder is gone, the lock file it left is not held.
            var after = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--dry-run", "--no-web");
            Assert.Equal(0, after.Exit);
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_port_in_time_wait_and_a_leftover_lock_file_dont_refuse_a_new_dev()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-timewait-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var port = FreePort();
            var database = MakeSqliteProject(project, port);
            using (var listener = new TcpListener(IPAddress.Loopback, port))
            {
                listener.Start();
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
                using var accepted = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
                // The server side closes first, so its end of the connection stays in TIME_WAIT on the host's port.
                accepted.Close();
                listener.Stop();
            }
            var run = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--dry-run", "--no-web");
            Assert.Equal(0, run.Exit);
            Assert.StartsWith("arc_", (string?)run.Envelope["meta"]!["confirmToken"], StringComparison.Ordinal);
            Assert.Equal("old database", File.ReadAllText(database));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    private sealed record DevRun(int Exit, string Out, string Error)
    {
        public JsonObject Envelope => JsonNode.Parse(Out.Trim().Split('\n')[^1])!.AsObject();

        public JsonNode? Data => Envelope["data"];
    }

    private static async Task<DevRun> RunDevAsync(string project, string configDir, bool terminal, string input, params string[] args) =>
        await RunDevAsync(project, configDir, terminal, input, agent: false, args);

    private static async Task<DevRun> RunDevAsync(string project, string configDir, bool terminal, string input, bool agent, params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var context = Context(project, configDir, terminal, input, stdout, stderr, agent);
        var exit = await AroniaCli.RunAsync(args, context, TestContext.Current.CancellationToken);
        return new DevRun(exit, stdout.ToString(), stderr.ToString());
    }

    private static async Task<DevRun> RunDevWithCommandAsync(string project, string configDir, bool terminal, string input, string command, params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var context = Context(project, configDir, terminal, input, stdout, stderr, agent: false, command);
        var exit = await AroniaCli.RunAsync(args, context, TestContext.Current.CancellationToken);
        return new DevRun(exit, stdout.ToString(), stderr.ToString());
    }

    private static CliContext Context(string project, string configDir, bool terminal, string input, TextWriter stdout, TextWriter stderr, bool agent = false, string? command = null) =>
        Context(project, configDir, terminal, new StringReader(input), stdout, stderr, agent, command);

    private static CliContext Context(string project, string configDir, bool terminal, TextReader input, TextWriter stdout, TextWriter stderr, bool agent = false, string? command = null) => new()
    {
        Out = stdout,
        Error = stderr,
        IsTerminal = terminal,
        IsInteractive = terminal,
        In = input,
        WorkingDirectory = project,
        ProcessPath = "/usr/local/bin/aronia",
        GetEnvironmentVariable = name => name switch
        {
            "ARONIA_CONFIG_DIR" => configDir,
            "ARONIA_DEV_LOCK_DIR" => Path.Combine(configDir, "dev-locks"),
            "ARONIA_AGENT" => agent ? "1" : "0",
            "ARONIA_COMMAND" => command,
            _ => null,
        },
    };

    private static string MakeSqliteProject(string folder, int? hostPort = null)
    {
        var port = hostPort ?? FreePort();
        File.WriteAllText(Path.Combine(folder, ProjectConfig.FileName), $$"""
            { "environments": { "local": { "url": "http://127.0.0.1:{{port}}" } }, "dev": { "host": "Site.Cms", "storage": "sqlite" } }
            """);
        var host = Directory.CreateDirectory(Path.Combine(folder, "Site.Cms")).FullName;
        Directory.CreateDirectory(Path.Combine(host, "data"));
        File.WriteAllText(Path.Combine(host, "appsettings.Development.json"), """
            { "ConnectionStrings": { "aronia": "Data Source=data/aronia.db" } }
            """);
        var file = Path.Combine(host, "data", "aronia.db");
        File.WriteAllText(file, "old database");
        return file;
    }

    private static int FreePort()
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var port = Random.Shared.Next(20_000, 30_000);
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                return port;
            }
            catch (SocketException exception) when (exception.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
            }
        }
        throw new InvalidOperationException("No free port between 20000 and 29999.");
    }

    private static string? FindOnPath(string name)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var candidate in new[] { Path.Combine(directory, name), Path.Combine(directory, name + ".exe") })
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        return null;
    }

    private sealed class OnReadLine(Func<string?> readLine) : TextReader
    {
        public override string? ReadLine() => readLine();
    }

    /// <summary>
    /// A server on loopback that answers /health/ready (200, or a queued status, with the given dev run header) and
    /// /api/authoring/v1/meta (200 for the accepted token, else 401).
    /// </summary>
    private sealed class FakeHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public FakeHttpServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(LoopAsync);
        }

        public int Port { get; }

        public string? DevRun { get; init; }

        public string? AcceptedToken { get; init; }

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            var stream = client.GetStream();
                            var buffer = new byte[8192];
                            var read = await stream.ReadAsync(buffer, _stop.Token);
                            var lines = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n");
                            var path = lines[0].Split(' ') is { Length: > 1 } parts ? parts[1].Split('?')[0] : "/";
                            var authorization = lines.FirstOrDefault(line => line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))?.Split(':', 2)[1].Trim();
                            int status;
                            string body;
                            string? header = null;
                            string? contentType = null;
                            if (path == "/health/ready")
                            {
                                status = 200;
                                body = "Healthy";
                                header = DevRun is null ? null : $"Aronia-Dev-Run: {DevRun}\r\n";
                            }
                            else if (path == "/api/authoring/v1/meta" && AcceptedToken is not null && authorization == "Bearer " + AcceptedToken)
                            {
                                status = 200;
                                body = """{"environment":"development","actor":{"id":"local-developer"}}""";
                                contentType = "application/json";
                            }
                            else
                            {
                                status = 404;
                                body = "";
                            }
                            var response = Encoding.ASCII.GetBytes(
                                $"HTTP/1.1 {status} {(status == 200 ? "OK" : status == 404 ? "Not Found" : "Status")}\r\n" +
                                (contentType is null ? "" : $"Content-Type: {contentType}\r\n") +
                                header +
                                $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
                            await stream.WriteAsync(response, _stop.Token);
                        }
                        catch (Exception exception) when (exception is IOException or OperationCanceledException or SocketException)
                        {
                        }
                    }
                });
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch (OperationCanceledException)
            {
            }
            _stop.Dispose();
        }
    }

    private static string WithHash(string skillMd, string reference)
    {
        var body = skillMd.Split("\n---\n", 2)[1].TrimStart('\n');
        var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body + "\n\u0000\n" + reference)))[..32];
        var recorded = SkillGenerator.RecordedHash(skillMd)!;
        return skillMd.Replace(recorded, hash, StringComparison.Ordinal);
    }
}
