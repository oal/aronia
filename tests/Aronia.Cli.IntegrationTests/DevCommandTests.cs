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
            TestContext.Current.CancellationToken);

        Assert.False(applied);
        Assert.Contains("Seed: plan.yaml failed: ", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("noSuchField", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("aronia seed", stderr.ToString(), StringComparison.Ordinal);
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

    private static CliContext Context(string project, string configDir, bool terminal, string input, TextWriter stdout, TextWriter stderr, bool agent = false) => new()
    {
        Out = stdout,
        Error = stderr,
        IsTerminal = terminal,
        IsInteractive = terminal,
        In = new StringReader(input),
        WorkingDirectory = project,
        ProcessPath = "/usr/local/bin/aronia",
        GetEnvironmentVariable = name => name switch { "ARONIA_CONFIG_DIR" => configDir, "ARONIA_AGENT" => agent ? "1" : "0", _ => null },
    };

    private static string MakeSqliteProject(string folder)
    {
        File.WriteAllText(Path.Combine(folder, ProjectConfig.FileName), """
            { "environments": { "local": { "url": "http://localhost:5180" } }, "dev": { "host": "Site.Cms", "storage": "sqlite" } }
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

    private static string WithHash(string skillMd, string reference)
    {
        var body = skillMd.Split("\n---\n", 2)[1].TrimStart('\n');
        var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body + "\n\u0000\n" + reference)))[..32];
        var recorded = SkillGenerator.RecordedHash(skillMd)!;
        return skillMd.Replace(recorded, hash, StringComparison.Ordinal);
    }
}
