using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Aronia.AspNetCore;
using Aronia.Operations.Schema;
using Aronia.Postgres;
using Aronia.Sqlite;
using Aronia.Storage;
using Aronia.TestModel;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>schema check</c> (docs/spec/04-schema.md#checking-before-a-deploy): what startup would do with the plan and whether published entries compute,
/// read by a program that starts no host and writes nothing. That the program does this from its arguments is <c>SchemaCheckProgramTests</c>.
/// </summary>
public sealed class SchemaCheckTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string FileOf(string connectionString) => new SqliteConnectionStringBuilder(connectionString).DataSource;

    /// <summary>A new build beside <paramref name="host"/>'s database that has started nothing, as the program that checks is.</summary>
    private static async Task<(DeployCheckReport Report, int Exit, string Text, JsonObject Json)> CheckAsync(AroniaTestHost host, bool development = true,
        string? connectionString = null, bool? people = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = development ? "Development" : "Production" });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<ISchemaPolicy>(new SchemaPolicy(people is true ? false : development));
        // Everything the check reads on Postgres goes through a user that may only read.
        var target = connectionString ?? (SqliteTestStorage.Selected ? host.ConnectionString : await ReadOnlyUserAsync(host));
        builder.AddAronia(cms =>
        {
            (target.StartsWith("Data Source=", StringComparison.Ordinal) ? cms.UseSqlite(FileOf(target)) : cms.UsePostgres(target))
                .AddContentModel<EditedModel>().AddSite<MainSite>().AddSite<DocsSite>();
        });
        await using var app = builder.Build();
        using var output = new StringWriter();
        var command = SchemaCheckCommand.Parse(["schema", "check", "--json"])!;
        var exit = await command.RunAsync(app.Services, output, TextWriter.Null, Ct);
        var report = await new DeployCheck(app.Services).RunAsync(null, Ct);
        return (report, exit, SchemaCheckCommand.Text(report), JsonNode.Parse(output.ToString())!.AsObject());
    }

    /// <summary>Every row of every table of Aronia's, or on SQLite the database file and its log, byte for byte.</summary>
    private static async Task<string> SnapshotAsync(AroniaTestHost host)
    {
        if (SqliteTestStorage.Selected)
        {
            var file = FileOf(host.ConnectionString);
            var bytes = new List<string>();
            foreach (var path in new[] { file, file + "-wal" })
            {
                bytes.Add(File.Exists(path) ? Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, Ct))) : "none");
            }
            return string.Join(' ', bytes);
        }
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname = 'aronia' ORDER BY 1", connection))
        {
            await using var reader = await list.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                tables.Add(reader.GetString(0));
            }
        }
        var rows = new List<string>();
        foreach (var table in tables)
        {
            await using var digest = new NpgsqlCommand($"SELECT coalesce(md5(string_agg(t::text, chr(10) ORDER BY t::text)), '') FROM aronia.\"{table}\" t", connection);
            rows.Add(table + " " + (string)(await digest.ExecuteScalarAsync(Ct))!);
        }
        return string.Join('\n', rows);
    }

    /// <summary>A Postgres user that may read Aronia's schema and nothing else.</summary>
    private static async Task<string> ReadOnlyUserAsync(AroniaTestHost host)
    {
        var connection = new NpgsqlConnectionStringBuilder(host.ConnectionString);
        var (owner, user) = (connection.Username!, "check_" + Guid.NewGuid().ToString("N"));
        foreach (var statement in new[]
        {
            $"CREATE ROLE {user} LOGIN PASSWORD 'reads'",
            $"GRANT USAGE ON SCHEMA aronia TO {user}",
            $"GRANT SELECT ON ALL TABLES IN SCHEMA aronia TO {user}",
            $"ALTER DEFAULT PRIVILEGES FOR ROLE {owner} IN SCHEMA aronia GRANT SELECT ON TABLES TO {user}",
        })
        {
            await Database.ExecuteAsync(host, statement);
        }
        connection.Username = user;
        connection.Password = "reads";
        return connection.ConnectionString;
    }

    private static Task LegacyValueAsync(AroniaTestHost host, string author) => Database.ExecuteAsync(host,
        "UPDATE aronia.versions SET data = data || '{\"legacy\":\"old\"}' WHERE entry_id = $1::uuid AND locale = ''", author);

    private static void Legacy(JsonObject manifest) => SchemaPlanTests.Type(manifest, "author")["fields"]!.AsArray().Add(JsonNode.Parse(
        """{ "key": "legacy", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "retired": true }"""));

    [Fact]
    public async Task With_nothing_pending_the_deploy_goes_through_and_nothing_is_written()
    {
        UncomputedPlanTests.UseCard(new UncomputedPlanTests.Getter { Throws = false });
        await using var host = await EditedModel.StartAsync();
        await UncomputedPlanTests.PublishAsync(host, "Kari", "Ola");
        var before = await SnapshotAsync(host);

        var check = await CheckAsync(host);

        Assert.True(check.Report.Outcome == DeployCheckOutcome.Ok, check.Text);
        Assert.Equal(0, check.Exit);
        Assert.Equal(2, check.Report.Computed);
        Assert.Empty(check.Report.Plan!.Steps);
        Assert.True((bool)check.Json["ok"]!);
        Assert.Equal("ok", (string?)check.Json["data"]!["outcome"]);
        Assert.Equal(before, await SnapshotAsync(host));
    }

    /// <summary>The delayed variant: only the getter's body changed, so no plan step touches the type.</summary>
    [Fact]
    public async Task A_getter_that_throws_in_a_type_the_plan_leaves_alone_is_found()
    {
        var getter = new UncomputedPlanTests.Getter { Throws = false };
        UncomputedPlanTests.UseCard(getter, initials: true);
        await using var host = await EditedModel.StartAsync();
        var ids = await UncomputedPlanTests.PublishAsync(host, [.. Enumerable.Range(1, 8).Select(i => $"Unlucky {i}"), "Ola"]);
        getter.Throws = true;
        var before = await SnapshotAsync(host);

        var check = await CheckAsync(host);

        Assert.Equal(5, check.Exit);
        Assert.Equal(DeployCheckOutcome.GetterThrew, check.Report.Outcome);
        Assert.Empty(check.Report.Plan!.Steps);
        var finding = Assert.Single(check.Report.Findings);
        Assert.Equal(("author", "card", 8L, "DivideByZeroException"), (finding.Type, finding.Field, finding.Entries, finding.Exception));
        var failing = ids[..8].Select(Guid.Parse).Order().ToList();
        Assert.Equal(failing.Take(5), finding.Ids);
        Assert.StartsWith("No card for Unlucky", finding.Message, StringComparison.Ordinal);
        Assert.Equal(9, check.Report.Computed);
        Assert.Contains($"author.card: 8 entries: {string.Join(", ", failing.Take(5))} and 3 more", check.Text, StringComparison.Ordinal);
        Assert.Equal(8, (int)check.Json["data"]!["computed"]!["failures"]![0]!["entries"]!);
        Assert.Equal(before, await SnapshotAsync(host));
    }

    [Fact]
    public async Task A_destructive_step_needs_approval_outside_development_until_a_person_has_given_it()
    {
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync(configure: cms => cms.Services.AddSingleton<ISchemaPolicy>(new SchemaPolicy(development: false)));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await LegacyValueAsync(host, author);
        await SchemaPlanTests.PretendAppliedAsync(host, Legacy);
        var before = await SnapshotAsync(host);

        var check = await CheckAsync(host, people: true);

        Assert.Equal(6, check.Exit);
        Assert.Equal(DeployCheckOutcome.NeedsApproval, check.Report.Outcome);
        Assert.True(check.Report.ApprovalNeeded);
        Assert.Contains(check.Report.Plan!.Steps, s => s is { Destructive: true, Field: "legacy" });
        Assert.Contains(check.Report.PlanHash!, check.Text, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync(host));

        await host.Executor.ExecuteAsync(new ApproveSchemaPlan { PlanHash = check.Report.PlanHash! },
            new Operations.ExecutionOptions(await SchemaPlanTests.SteppedUpPersonAsync(host)), Ct);
        var approved = await CheckAsync(host, people: true);
        Assert.True(approved.Report.Outcome == DeployCheckOutcome.Ok, approved.Text);
        Assert.Contains(approved.Report.Warnings, w => w.Contains("--plan " + check.Report.PlanHash, StringComparison.Ordinal));
    }

    /// <summary>In development nobody approves: the host starts with the plan pending, and an explicit apply runs it.</summary>
    [Fact]
    public async Task In_development_a_destructive_step_needs_no_approval()
    {
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await LegacyValueAsync(host, author);
        await SchemaPlanTests.PretendAppliedAsync(host, Legacy);

        var check = await CheckAsync(host);

        Assert.Equal(0, check.Exit);
        Assert.Contains(check.Report.Warnings, w => w.Contains("schema apply --allow-destructive", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Several_problems_are_all_reported_and_the_most_serious_decides_the_exit_code()
    {
        var getter = new UncomputedPlanTests.Getter { Throws = false };
        UncomputedPlanTests.UseCard(getter);
        await using var host = await EditedModel.StartAsync();
        var ids = await UncomputedPlanTests.PublishAsync(host, "Unlucky Kari");
        await LegacyValueAsync(host, ids[0]);
        // A destructive step, and a kind change, which no apply does.
        await SchemaPlanTests.PretendAppliedAsync(host, m =>
        {
            Legacy(m);
            EditedModel.Field(m, "author", "name")["kind"] = "slug";
        });
        getter.Throws = true;

        var check = await CheckAsync(host, people: true);

        Assert.Equal(3, check.Exit);
        Assert.Equal(DeployCheckOutcome.Refused, check.Report.Outcome);
        Assert.Contains(check.Report.Plan!.Steps, s => !s.Supported);
        Assert.NotEmpty(check.Report.Refusals);
        Assert.True(check.Report.ApprovalNeeded);
        Assert.Single(check.Report.Findings);
        Assert.Contains("refused", check.Text, StringComparison.Ordinal);
        Assert.Contains("author.card", check.Text, StringComparison.Ordinal);
        Assert.Contains("Approval:", check.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_newer_system_schema_is_refused_as_at_startup_and_an_older_one_is_said()
    {
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync();
        await ExecuteAsync(host, "DELETE FROM aronia.system_migrations WHERE version = (SELECT max(version) FROM aronia.system_migrations)",
            "DELETE FROM system_migrations WHERE version = (SELECT max(version) FROM system_migrations)");
        var older = await CheckAsync(host);
        Assert.True(older.Report.Outcome == DeployCheckOutcome.Ok, older.Text);
        Assert.Equal(SystemSchemaState.Older, older.Report.Database);
        Assert.Contains(older.Report.Warnings, w => w.Contains("older than this build's", StringComparison.Ordinal));

        await ExecuteAsync(host, "INSERT INTO aronia.system_migrations (version, name) VALUES (9999, '9999_later')", "PRAGMA user_version = 9999");
        var newer = await CheckAsync(host);
        Assert.Equal(3, newer.Exit);
        Assert.Contains(newer.Report.Refusals, r => r.Contains("upgraded by a newer version", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_step_is_named_and_exits_three()
    {
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync();
        await SchemaPlanTests.PretendAppliedAsync(host, m => EditedModel.Field(m, "author", "name")["kind"] = "slug");
        var before = await SnapshotAsync(host);

        var check = await CheckAsync(host);

        Assert.Equal(3, check.Exit);
        Assert.Equal(DeployCheckOutcome.Refused, check.Report.Outcome);
        var step = Assert.Single(check.Report.Plan!.Steps, s => !s.Supported);
        Assert.Contains(step.Description, check.Report.Refusals);
        Assert.Contains("refused", check.Text, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync(host));
    }

    [Fact]
    public async Task A_database_from_another_environment_is_a_warning_and_the_plan_is_the_same()
    {
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync();
        var before = await SnapshotAsync(host);

        var check = await CheckAsync(host, development: false);

        Assert.True(check.Report.Outcome == DeployCheckOutcome.Ok, check.Text);
        Assert.Contains(check.Report.Warnings, w => w.Contains("belongs to another environment", StringComparison.Ordinal));
        Assert.Contains("restored mode", check.Text, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync(host));
    }

    private static async Task ExecuteAsync(AroniaTestHost host, string postgres, string sqlite)
    {
        await using var database = await TestDb.OpenAsync(host);
        await database.ExecuteAsync(database.Of(postgres, sqlite));
    }

    [Fact]
    public async Task An_empty_database_has_nothing_to_check_and_stays_empty()
    {
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync();
        string connectionString;
        var file = Path.Combine(Path.GetTempPath(), $"aronia-check-{Guid.NewGuid():N}.db");
        if (SqliteTestStorage.Selected)
        {
            connectionString = "Data Source=" + file;
        }
        else
        {
            var empty = new NpgsqlConnectionStringBuilder(host.ConnectionString) { Database = "check_" + Guid.NewGuid().ToString("N") };
            await Database.ExecuteAsync(host, $"CREATE DATABASE {empty.Database}");
            connectionString = empty.ConnectionString;
        }

        var check = await CheckAsync(host, connectionString: connectionString);

        Assert.Equal(0, check.Exit);
        Assert.Contains("there is no content to check", check.Text, StringComparison.Ordinal);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task A_database_out_of_reach_is_not_checked()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite has no server; a locked file is SchemaCheckProgramTests'.");
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync();

        var check = await CheckAsync(host, connectionString: "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=5");

        Assert.Equal(4, check.Exit);
        Assert.False((bool)check.Json["ok"]!);
        Assert.Equal("databaseUnreachable", (string?)check.Json["error"]!["reason"]);
    }

    [Theory]
    [InlineData("schema check", true, false, null)]
    [InlineData("schema check --json", true, true, null)]
    [InlineData("schema check --Aronia:Environment=production --environment Staging --json", true, true, null)]
    [InlineData("schema check --jsno", true, false, "Unknown option '--jsno'.")]
    [InlineData("schema check --json --Aronia:Environment=production", true, true, "--json takes no value and goes last.")]
    [InlineData("schema check --json=true", true, false, "--json takes no value and goes last.")]
    [InlineData("schema check --environment", true, false, "Option '--environment' needs a value.")]
    [InlineData("schema check now", false, false, null)]
    [InlineData("schema", false, false, null)]
    [InlineData("schema checks", false, false, null)]
    [InlineData("seed schema check", false, false, null)]
    public void Only_schema_check_with_its_options_is_taken(string line, bool taken, bool json, string? usage)
    {
        var command = SchemaCheckCommand.Parse(line.Split(' '));

        Assert.Equal((taken, json, usage), (command is not null, command?.Json ?? false, command?.Usage));
    }
}
