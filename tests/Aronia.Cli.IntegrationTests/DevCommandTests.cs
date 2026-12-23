using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Commands;
using Aronia.Cli.Config;
using Aronia.Cli.Host;
using Aronia.Cli.Output;
using Aronia.Cli.Skill;
using Aronia.Testing;
using Microsoft.Data.Sqlite;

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
    public async Task Dev_reset_without_a_terminal_stops_with_counts_and_a_confirm_command()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-confirm-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project, entries: 3, drafts: 2, users: 1, tokens: 4, events: 5);

            var run = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--no-web", "--no-seed");

            Assert.Equal(6, run.Exit);
            var problem = run.Envelope["error"]!.AsObject();
            Assert.Equal("needs_confirmation", (string?)problem["code"]);
            Assert.Equal("confirmTokenRequired", (string?)problem["reason"]);
            var token = (string?)problem["details"]!["confirmToken"];
            Assert.StartsWith("arc_", token, StringComparison.Ordinal);
            var dryRun = problem["details"]!["dryRun"]!;
            Assert.Equal(3L, (long?)dryRun["entries"]);
            Assert.Equal(2L, (long?)dryRun["drafts"]);
            Assert.Equal(1L, (long?)dryRun["users"]);
            Assert.Equal(4L, (long?)dryRun["apiTokens"]);
            Assert.Equal(true, (bool?)dryRun["counted"]);
            Assert.Equal($"aronia dev --reset --no-web --no-seed --confirm {token}", (string?)problem["fix"]!["command"]);
            Assert.Contains("Reset: starting from an empty database loses all content (3 entries, 2 drafts), local users (1), passkeys and API tokens (4)", run.Error, StringComparison.Ordinal);
            Assert.True(File.Exists(database));
            Assert.Equal(3L, Scalar(database, "SELECT count(*) FROM entries"));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task Dev_reset_dry_run_returns_the_token_and_changes_nothing()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-dry-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project, entries: 3, drafts: 2, users: 1, tokens: 4, events: 5);

            var run = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--dry-run", "--no-web");

            Assert.Equal(0, run.Exit);
            Assert.Equal(true, (bool?)run.Envelope["meta"]!["dryRun"]);
            Assert.StartsWith("arc_", (string?)run.Envelope["meta"]!["confirmToken"], StringComparison.Ordinal);
            Assert.Equal(3L, (long?)run.Data!["entries"]);
            Assert.Equal(2L, (long?)run.Data!["drafts"]);
            Assert.Equal(1L, (long?)run.Data!["users"]);
            Assert.Equal(4L, (long?)run.Data!["apiTokens"]);
            Assert.Contains("Reset: starting from an empty database", run.Error, StringComparison.Ordinal);
            Assert.Equal(3L, Scalar(database, "SELECT count(*) FROM entries"));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task Dev_reset_confirm_token_is_refused_after_content_changed_or_for_another_database()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-token-").FullName;
        var other = Directory.CreateTempSubdirectory("aronia-dev-other-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project, entries: 3, drafts: 2, users: 1, tokens: 4, events: 5);
            var first = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--no-web");
            var token = (string?)first.Envelope["error"]!["details"]!["confirmToken"];
            Assert.NotNull(token);

            // Content changed after the token was issued.
            Execute(database, "INSERT INTO entries (id, revision) VALUES (99, 1); INSERT INTO events (type) VALUES ('edited');");
            var changed = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--confirm", token, "--no-web");
            Assert.Equal(5, changed.Exit);
            var stale = changed.Envelope["error"]!.AsObject();
            Assert.Equal("conflict", (string?)stale["code"]);
            Assert.Equal("approvalStale", (string?)stale["reason"]);
            Assert.Equal(4L, Scalar(database, "SELECT count(*) FROM entries"));

            // The same token against another database.
            var second = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--no-web");
            var fresh = (string?)second.Envelope["error"]!["details"]!["confirmToken"];
            Assert.NotNull(fresh);
            var otherDatabase = MakeSqliteProject(other, entries: 7, drafts: 0, users: 0, tokens: 0, events: 0);
            var wrong = await RunDevAsync(other, configDir, terminal: false, input: "", "dev", "--reset", "--confirm", fresh, "--no-web");
            Assert.Equal(1, wrong.Exit);
            var bad = wrong.Envelope["error"]!.AsObject();
            Assert.Equal("usage", (string?)bad["code"]);
            Assert.Equal("badConfirmToken", (string?)bad["reason"]);
            Assert.Equal(7L, Scalar(otherDatabase, "SELECT count(*) FROM entries"));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(other, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task Dev_reset_confirmation_on_a_terminal_declines_changes_nothing_and_requires_counting_an_unreadable_file()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-confirm-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project, entries: 3, drafts: 2, users: 1, tokens: 4, events: 5);

            var declined = await RunDevAsync(project, configDir, terminal: true, input: "n\n", "dev", "--reset", "--no-web");
            Assert.Equal(130, declined.Exit);
            Assert.Contains("error: Not confirmed; nothing changed.", declined.Error, StringComparison.Ordinal);
            Assert.Contains("(cancelled/notConfirmed)", declined.Error, StringComparison.Ordinal);
            Assert.Contains("all content (3 entries, 2 drafts), local users (1), passkeys and API tokens (4)", declined.Error, StringComparison.Ordinal);
            Assert.Contains("Reset the database? [y/N]", declined.Error, StringComparison.Ordinal);
            Assert.Equal(3L, Scalar(database, "SELECT count(*) FROM entries"));

            // An unreadable file is still reset only after confirmation, saying what kinds are lost without counts.
            File.WriteAllText(database, "not a database");
            var unreadable = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--no-web");
            Assert.Equal(6, unreadable.Exit);
            var dryRun = unreadable.Envelope["error"]!["details"]!["dryRun"]!;
            Assert.Equal(false, (bool?)dryRun["counted"]);
            Assert.Null(dryRun["entries"]);
            Assert.NotNull(dryRun["countsUnavailable"]);
            Assert.Contains("all content (entries and drafts), local users, passkeys and API tokens", unreadable.Error, StringComparison.Ordinal);
            Assert.Equal("not a database", File.ReadAllText(database));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task Dev_reset_on_a_terminal_accepts_with_the_same_facts_and_a_missing_database_file_is_empty()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-accept-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project, entries: 3, drafts: 2, users: 1, tokens: 4, events: 5);
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var context = Context(project, configDir, terminal: true, input: "y\n", stdout, stderr);
            var facts = await DevReset.ProbeAsync(null, "unused", database, TestContext.Current.CancellationToken);
            var authorization = await DevReset.AuthorizeAsync(context, new CliOutput(context, OutputFormat.Text), CliOutput.Log(context), facts, dryRun: false, confirm: null,
                TestContext.Current.CancellationToken);
            Assert.False(authorization.DryRun);
            Assert.Contains("all content (3 entries, 2 drafts), local users (1), passkeys and API tokens (4)", stderr.ToString(), StringComparison.Ordinal);
            Assert.Contains("Reset the database? [y/N]", stderr.ToString(), StringComparison.Ordinal);
            Assert.Equal(3L, Scalar(database, "SELECT count(*) FROM entries"));

            // No SQLite file yet: the counts are zero and the confirmation is still required.
            File.Delete(database);
            var missing = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--no-web");
            Assert.Equal(6, missing.Exit);
            Assert.Equal(0L, (long?)missing.Envelope["error"]!["details"]!["dryRun"]!["entries"]);
            Assert.False(File.Exists(database));

            // An expired token is refused.
            var missingFacts = await DevReset.ProbeAsync(null, "unused", database, TestContext.Current.CancellationToken);
            var expiredContext = Context(project, configDir, terminal: false, input: "", TextWriter.Null, TextWriter.Null);
            var expired = ResetConfirmTokens.Issue(expiredContext, missingFacts, DateTimeOffset.UtcNow.AddMinutes(-20));
            var refused = Assert.Throws<CliProblemException>(() => ResetConfirmTokens.ValidateAndClaim(expiredContext, expired, missingFacts));
            Assert.Equal(("usage", "badConfirmToken"), (refused.Problem.Code, refused.Problem.Reason));
            Assert.Contains("expired", refused.Problem.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task Dev_reset_confirm_token_is_single_use_and_given_back_when_the_reset_fails_before_it()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-use-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project, entries: 1, drafts: 0, users: 0, tokens: 0, events: 0);
            var context = Context(project, configDir, terminal: false, input: "", TextWriter.Null, TextWriter.Null);
            var log = CliOutput.Log(context);
            var output = new CliOutput(context, OutputFormat.Text);
            var facts = await DevReset.ProbeAsync(null, "unused", database, TestContext.Current.CancellationToken);
            var token = ResetConfirmTokens.Issue(context, facts);
            var claimed = await DevReset.AuthorizeAsync(context, output, log, facts, dryRun: false, confirm: token, TestContext.Current.CancellationToken);
            claimed.Release();
            var retried = await DevReset.AuthorizeAsync(context, output, log, facts, dryRun: false, confirm: token, TestContext.Current.CancellationToken);
            DevCommand.ResetSqliteFile(log, database);
            retried.Complete();

            Assert.False(File.Exists(database));
            var used = Assert.Throws<CliProblemException>(() => ResetConfirmTokens.ValidateAndClaim(context, token, facts));
            Assert.Equal(("usage", "badConfirmToken"), (used.Problem.Code, used.Problem.Reason));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task Dev_reset_for_an_agent_on_a_terminal_still_stops_for_confirmation()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-agent-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project, entries: 2, drafts: 1, users: 0, tokens: 0, events: 1);

            var run = await RunDevAsync(project, configDir, terminal: true, input: "y\n", agent: true, "dev", "--reset", "--no-web");

            Assert.Equal(6, run.Exit);
            Assert.Contains("error: aronia dev --reset empties the database, losing all content, local users, passkeys and API tokens, so it needs confirming. Nothing changed yet.", run.Error, StringComparison.Ordinal);
            Assert.Contains("fix:  aronia dev --reset --no-web --confirm arc_", run.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("Reset the database? [y/N]", run.Error, StringComparison.Ordinal);
            Assert.Equal(2L, Scalar(database, "SELECT count(*) FROM entries"));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task Dev_reset_reads_counts_from_a_wal_database_while_the_host_has_it_open()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-wal-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            var database = MakeSqliteProject(project, entries: 3, drafts: 2, users: 1, tokens: 4, events: 5);
            using var open = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ConnectionString);
            open.Open();
            using (var command = open.CreateCommand())
            {
                command.CommandText = "PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;";
                command.ExecuteNonQuery();
                command.CommandText = "INSERT INTO entries (id, revision) VALUES (10, 2); INSERT INTO events (type) VALUES ('entry.draftSaved');";
                command.ExecuteNonQuery();
            }
            Assert.True(File.Exists(database + "-wal"));

            var run = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--dry-run", "--no-web");

            Assert.Equal(0, run.Exit);
            Assert.Equal(4L, (long?)run.Data!["entries"]);
            Assert.Contains("4 entries", run.Error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public async Task Dev_reset_reads_counts_from_the_aronia_sqlite_schema()
    {
        var project = Directory.CreateTempSubdirectory("aronia-dev-schema-").FullName;
        var configDir = Directory.CreateTempSubdirectory("aronia-dev-config-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(project, ProjectConfig.FileName), """
                { "environments": { "local": { "url": "http://localhost:5180" } }, "dev": { "host": "Site.Cms", "storage": "sqlite" } }
                """);
            var host = Directory.CreateDirectory(Path.Combine(project, "Site.Cms")).FullName;
            Directory.CreateDirectory(Path.Combine(host, "data"));
            File.WriteAllText(Path.Combine(host, "appsettings.Development.json"), """
                { "ConnectionStrings": { "aronia": "Data Source=data/aronia.db" } }
                """);
            var database = Path.Combine(host, "data", "aronia.db");
            Execute(database, File.ReadAllText(Repo.PathOf("src", "Aronia.Sqlite", "Migrations", "0009_baseline.sql")));
            Execute(database, """
                INSERT INTO events (id, type, retention, actor, payload, at) VALUES
                  ('e1', 'entry.draftSaved', 'draft', '{}', '{}', '2026-01-01T00:00:00Z'),
                  ('e2', 'entry.draftSaved', 'draft', '{}', '{}', '2026-01-01T00:00:01Z'),
                  ('e3', 'entry.published', 'audit', '{}', '{}', '2026-01-01T00:00:02Z');
                INSERT INTO users (id, created_at) VALUES ('u1', '2026-01-01T00:00:00Z'), ('u2', '2026-01-01T00:00:00Z');
                INSERT INTO entries (id, type, created_at, created_by) VALUES
                  ('en1', 'page', '2026-01-01T00:00:00Z', '{}'),
                  ('en2', 'page', '2026-01-01T00:00:00Z', '{}');
                INSERT INTO parts (entry_id, locale, created_at, updated_at) VALUES
                  ('en1', '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
                INSERT INTO drafts (entry_id, locale, revision, data, changed_fields, bases, updated_by, updated_at) VALUES
                  ('en1', '', 1, '{}', '[]', '{}', '{}', '2026-01-01T00:00:00Z');
                """);

            var run = await RunDevAsync(project, configDir, terminal: false, input: "", "dev", "--reset", "--dry-run");

            Assert.Equal(0, run.Exit);
            Assert.Equal(2L, (long?)run.Data!["entries"]);
            Assert.Equal(1L, (long?)run.Data!["drafts"]);
            Assert.Equal(2L, (long?)run.Data!["users"]);
            Assert.Equal(0L, (long?)run.Data!["apiTokens"]);
            Assert.Contains("2 entries, 1 draft", run.Error, StringComparison.Ordinal);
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

    private static string MakeSqliteProject(string folder, int entries, int drafts, int users, int tokens, int events)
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
        Execute(file, """
            CREATE TABLE entries (id INTEGER PRIMARY KEY, revision INTEGER NOT NULL);
            CREATE TABLE drafts (entry_id INTEGER NOT NULL, locale TEXT NOT NULL, changeset_id TEXT, revision INTEGER NOT NULL);
            CREATE TABLE users (id TEXT PRIMARY KEY);
            CREATE TABLE passkeys (credential_id BLOB PRIMARY KEY);
            CREATE TABLE api_tokens (id INTEGER PRIMARY KEY);
            CREATE TABLE events (position INTEGER PRIMARY KEY AUTOINCREMENT, type TEXT);
            """);
        for (var i = 0; i < entries; i++)
        {
            Execute(file, $"INSERT INTO entries (id, revision) VALUES ({i + 1}, 1)");
        }
        for (var i = 0; i < drafts; i++)
        {
            Execute(file, $"INSERT INTO drafts (entry_id, locale, revision) VALUES ({i + 1}, '', 1)");
        }
        for (var i = 0; i < users; i++)
        {
            Execute(file, $"INSERT INTO users (id) VALUES ('user-{i}')");
        }
        for (var i = 0; i < tokens; i++)
        {
            Execute(file, $"INSERT INTO api_tokens (id) VALUES ({i + 1})");
        }
        for (var i = 0; i < events; i++)
        {
            Execute(file, "INSERT INTO events (type) VALUES ('entry.draftSaved')");
        }
        return file;
    }

    private static void Execute(string file, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long Scalar(string file, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public void Dev_reset_with_no_sqlite_file_yet_is_already_empty()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-dev-missing-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, ProjectConfig.FileName), """{ "dev": { "host": "Site.Cms" } }""");
            var host = Directory.CreateDirectory(Path.Combine(folder, "Site.Cms")).FullName;
            File.WriteAllText(Path.Combine(host, "appsettings.Development.json"), """
                { "ConnectionStrings": { "aronia": "Data Source=data/aronia.db" } }
                """);
            var context = new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = folder };
            var config = ProjectConfig.Load(Path.Combine(folder, ProjectConfig.FileName), context);

            var file = DevCommand.SqliteDatabasePath(context, config);
            Assert.Equal(Path.Combine(host, "data", "aronia.db"), file);
            DevCommand.ResetSqliteFile(CliOutput.Log(context), file);
            Assert.False(File.Exists(file));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Dev_reset_refuses_a_sqlite_file_reached_through_a_symlink_outside_the_project()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-dev-link-").FullName;
        var outside = Directory.CreateTempSubdirectory("aronia-dev-link-outside-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, ProjectConfig.FileName), """{ "dev": { "host": "Site.Cms" } }""");
            var host = Directory.CreateDirectory(Path.Combine(folder, "Site.Cms")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(host, "data")).FullName;
            var target = Path.Combine(outside, "real.db");
            File.WriteAllText(target, "old");
            File.CreateSymbolicLink(Path.Combine(data, "aronia.db"), target);
            var context = new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = folder };
            var config = ProjectConfig.Load(Path.Combine(folder, ProjectConfig.FileName), context);

            var problem = Assert.Throws<CliProblemException>(() => DevCommand.SqliteDatabasePath(context, config)).Problem;
            Assert.Equal("badConfig", problem.Reason);
            Assert.Contains("outside the project", problem.Message, StringComparison.Ordinal);
            Assert.True(File.Exists(target));

            // A link through a folder that is a link itself.
            File.Delete(Path.Combine(data, "aronia.db"));
            Directory.CreateSymbolicLink(Path.Combine(data, "inner"), outside);
            File.CreateSymbolicLink(Path.Combine(data, "aronia.db"), "inner/real.db");
            Assert.Contains("outside the project", Assert.Throws<CliProblemException>(() => DevCommand.SqliteDatabasePath(context, config)).Problem.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(outside, recursive: true);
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
