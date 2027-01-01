using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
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

#pragma warning disable CA1416 // The tests that ask for a Unix file mode are skipped on Windows.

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
    private static async Task<WebApplication> BuildAppAsync(AroniaTestHost host, bool development = true, string? connectionString = null, bool? people = null,
        IReadOnlyDictionary<string, string?>? configuration = null, Action<IServiceCollection>? more = null, bool anyRoles = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = development ? "Development" : "Production" });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<ISchemaPolicy>(new SchemaPolicy(people is true ? false : development));
        if (configuration is not null)
        {
            builder.Configuration.AddInMemoryCollection(configuration);
        }
        // Everything the check reads on Postgres goes through a user that may only read.
        var target = connectionString ?? (SqliteTestStorage.Selected ? host.ConnectionString : await ReadOnlyUserAsync(host));
        builder.AddAronia(cms =>
        {
            (target.StartsWith("Data Source=", StringComparison.Ordinal)
                    ? cms.UseSqlite(FileOf(target), o => o.AnyRoles = anyRoles)
                    : cms.UsePostgres(target))
                .AddContentModel<EditedModel>().AddSite<MainSite>().AddSite<DocsSite>();
        });
        more?.Invoke(builder.Services);
        return builder.Build();
    }

    private static async Task<(DeployCheckReport Report, int Exit, string Text, JsonObject Json)> CheckAsync(AroniaTestHost host, bool development = true,
        string? connectionString = null, bool? people = null, IReadOnlyDictionary<string, string?>? configuration = null, bool anyRoles = false)
    {
        await using var app = await BuildAppAsync(host, development, connectionString, people, configuration, anyRoles: anyRoles);
        using var output = new StringWriter();
        var command = SchemaCheckCommand.Parse(["schema", "check", "--json"])!;
        var exit = await command.RunAsync(app.Services, output, TextWriter.Null, Ct);
        var report = await new DeployCheck(app.Services).RunAsync(null, Ct);
        return (report, exit, SchemaCheckCommand.Text(report), JsonNode.Parse(output.ToString())!.AsObject());
    }

    /// <summary>A real host started on a SQLite copy of the files, counted as it would serve them.</summary>
    private static async Task<long> PublishedAuthorsAsync(string path)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", Args = AroniaTestHost.WithoutFileWatching });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "development",
            ["Aronia:Authoring:DevelopmentToken"] = AroniaTestHost.DevelopmentToken,
            ["Aronia:Roles"] = "web",
        });
        builder.AddAronia(cms => cms.UseSqlite(path, o => o.AnyRoles = true).AddContentModel<EditedModel>().AddSite<MainSite>().AddSite<DocsSite>());
        await using var app = builder.Build();
        app.MapAronia();
        await app.StartAsync(Ct);
        var storage = app.Services.GetRequiredService<IStorage>();
        await using var read = await storage.BeginReadAsync(Ct);
        return await read.Content.CountEntriesAsync("author", EntryScope.Live, Ct);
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

    [Fact]
    public async Task The_plan_with_a_new_model_that_turns_matched_on_names_the_entries_to_align_before_a_deploy()
    {
        EditedModel.Use(m => EditedModel.Field(m, "form", "inputs").Remove("matched"));
        await using var host = await EditedModel.StartAsync();
        static JsonObject Input(string key, string label) => new()
        {
            ["key"] = key,
            ["type"] = "formInput",
            ["fields"] = new JsonObject { ["label"] = label, ["name"] = "inv-" + key },
        };
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Input("a", "A en")) },
        })).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Skjema" },
        })).Expect(HttpStatusCode.Created);
        await Database.ExecuteAsync(host,
            "UPDATE aronia.drafts SET data = jsonb_set(data, '{inputs}', $1::jsonb) WHERE entry_id = $2 AND locale = 'nb' AND changeset_id IS NULL",
            new JsonArray(Input("a", "A nb"), Input("b", "B nb")).ToJsonString(), Guid.Parse(id));

        EditedModel.Use(_ => { });
        var before = await SnapshotAsync(host);
        var check = await CheckAsync(host);

        Assert.Equal(3, check.Exit);
        Assert.Equal(DeployCheckOutcome.Refused, check.Report.Outcome);
        Assert.Contains(check.Report.Refusals, r => r.Contains("Turn on [Matched] for 'form.inputs'", StringComparison.Ordinal)
            && r.Contains(id, StringComparison.Ordinal) && r.Contains("entries.alignList", StringComparison.Ordinal));
        Assert.Contains(id, check.Text, StringComparison.Ordinal);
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
        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(System.Net.HttpStatusCode.OK).Json;

        var check = await CheckAsync(host, people: true);

        Assert.Equal(3, check.Exit);
        Assert.Equal(DeployCheckOutcome.Refused, check.Report.Outcome);
        Assert.Equal((string?)plan["planHash"], check.Report.PlanHash);
        Assert.Equal((string?)plan["approvalPath"], check.Report.ApprovalPath);
        Assert.True(JsonNode.DeepEquals(plan["plan"], check.Json["data"]!["plan"]), check.Text);
        Assert.Contains(check.Report.Plan!.Steps, s => !s.Supported && s.Type == "author" && s.Field == "name");
        Assert.NotEmpty(check.Report.Refusals);
        Assert.True(check.Report.ApprovalNeeded);
        Assert.Single(check.Report.Findings);
        Assert.Contains("refused", check.Text, StringComparison.Ordinal);
        Assert.Contains("author.card", check.Text, StringComparison.Ordinal);
        Assert.Contains("Approval:", check.Text, StringComparison.Ordinal);
        Assert.Contains("Start a host with this build", check.Text, StringComparison.Ordinal);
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
    public async Task A_newer_system_schema_allowed_by_setting_is_a_warning()
    {
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync();
        await ExecuteAsync(host, "INSERT INTO aronia.system_migrations (version, name) VALUES (9999, '9999_later')", "PRAGMA user_version = 9999");
        var before = await SnapshotAsync(host);

        var check = await CheckAsync(host, configuration: new Dictionary<string, string?> { ["Aronia:Storage:AllowNewerDatabase"] = "true" });

        Assert.Equal(0, check.Exit);
        Assert.True(check.Report.Outcome == DeployCheckOutcome.Ok, check.Text);
        Assert.Equal(SystemSchemaState.Newer, check.Report.Database);
        Assert.Contains(check.Report.Warnings, w => w.Contains("newer than this build's", StringComparison.Ordinal) && w.Contains("AllowNewerDatabase", StringComparison.Ordinal));
        Assert.Equal(before, await SnapshotAsync(host));
    }

    /// <summary>The report is the host's plan, with the same steps and hash, when a getter refuses a projected type.</summary>
    [Fact]
    public async Task A_plan_refused_by_a_throwing_getter_is_the_hosts_plan_and_exits_five()
    {
        var getter = new UncomputedPlanTests.Getter { Throws = false };
        UncomputedPlanTests.UseCard(getter, initials: true);
        await using var host = await EditedModel.StartAsync();
        await UncomputedPlanTests.PublishAsync(host, "Unlucky Kari", "Ola");
        getter.Throws = true;
        await SchemaPlanTests.PretendAppliedAsync(host, m => SchemaPlanTests.Type(m, "author")["computed"] = new JsonArray());
        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(System.Net.HttpStatusCode.OK).Json;

        var check = await CheckAsync(host);

        Assert.Equal(5, check.Exit);
        Assert.Equal(DeployCheckOutcome.GetterThrew, check.Report.Outcome);
        Assert.Equal((string?)plan["planHash"], check.Report.PlanHash);
        Assert.Equal((string?)plan["approvalPath"], check.Report.ApprovalPath);
        Assert.True(JsonNode.DeepEquals(plan["plan"], check.Json["data"]!["plan"]), check.Text);
        Assert.Contains(check.Report.Plan!.Steps, s => !s.Supported);
        Assert.Empty(check.Report.Refusals);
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

    /// <summary>A check beside a host that publishes and applies a plan: the host isn't blocked, and nothing half-applied is a refusal.</summary>
    [Fact]
    public async Task A_check_overlapping_a_publishing_host_and_a_plan_apply_does_not_block_it_or_refuse_it()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres; SQLite has one process at a time.");
        var getter = new UncomputedPlanTests.Getter { Throws = false };
        UncomputedPlanTests.UseCard(getter);
        await using var host = await EditedModel.StartAsync();
        await UncomputedPlanTests.PublishAsync(host, [.. Enumerable.Range(1, 30).Select(i => $"Author {i}")]);
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "News" } });
        await LegacyValueAsync(host, tag);
        await SchemaPlanTests.PretendAppliedAsync(host, m =>
        {
            LegacyOn(m, "tag");
            SchemaPlanTests.Type(m, "author")["computed"] = new JsonArray(new JsonObject { ["key"] = "card", ["kind"] = "text", ["format"] = null, ["nullable"] = false });
        });
        getter.Delay = TimeSpan.FromMilliseconds(100);
        using var entered = new ManualResetEventSlim();
        getter.Computing = () => entered.Set();

        await using var app = await BuildAppAsync(host);
        var check = new DeployCheck(app.Services).RunAsync(null, Ct);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5), Ct), "the check never reached the computed values");

        // The host publishes an entry and applies the destructive prune while the check is still computing entries.
        var hostWork = Task.WhenAll(
            Entries.CreateAndPublishAsync(host, Entries.Author("New Author")),
            host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true }));
        await hostWork.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        Assert.False(check.IsCompleted);
        var report = await check;

        Assert.True(report.Outcome == DeployCheckOutcome.Ok, string.Join("; ", report.Refusals.Concat(report.Unchecked)));
        Assert.Empty(report.Refusals);
        Assert.Equal("ok", JsonNamingPolicy.CamelCase.ConvertName(report.Outcome.ToString()));
    }

    private static void LegacyOn(JsonObject manifest, string type) => SchemaPlanTests.Type(manifest, type)["fields"]!.AsArray().Add(JsonNode.Parse(
        """{ "key": "legacy", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "retired": true }"""));

    private static async Task ExecuteAsync(AroniaTestHost host, string postgres, string sqlite)
    {
        await using var database = await TestDb.OpenAsync(host);
        await database.ExecuteAsync(database.Of(postgres, sqlite));
    }

    private static Dictionary<string, string> FolderFiles(string folder) =>
        Directory.EnumerateFiles(folder).ToDictionary(f => Path.GetFileName(f)!, f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))), StringComparer.Ordinal);

    private static void SetReadOnly(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    private static void SetWritable(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task On_SQLite_a_stopped_host_folder_and_a_read_only_copy_stay_as_they_were()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite files.");
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes.");
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync();
        var folder = Directory.CreateTempSubdirectory("aronia-check-stopped-").FullName;
        try
        {
            var file = Path.Combine(folder, "site.db");
            using (var storage = new SqliteStorage(new SqliteStorageOptions { Path = file }))
            {
                await storage.MigrateAsync(Ct);
            }
            var before = FolderFiles(folder);
            Assert.Contains("site.db-lock", before.Keys);
            var check = await CheckAsync(host, connectionString: "Data Source=" + file);
            Assert.True(check.Report.Outcome == DeployCheckOutcome.Ok, check.Text);
            Assert.Equal(before, FolderFiles(folder));

            var copy = Directory.CreateTempSubdirectory("aronia-check-readonly-").FullName;
            try
            {
                SetWritable(copy);
                foreach (var each in Directory.EnumerateFiles(folder))
                {
                    File.Copy(each, Path.Combine(copy, Path.GetFileName(each)));
                }
                var readOnlyBefore = FolderFiles(copy);
                SetReadOnly(copy);
                var readOnly = await CheckAsync(host, connectionString: "Data Source=" + Path.Combine(copy, "site.db"));
                Assert.True(readOnly.Report.Outcome == DeployCheckOutcome.Ok, readOnly.Text);
                Assert.Equal(readOnlyBefore, FolderFiles(copy));
            }
            finally
            {
                SetWritable(copy);
                Directory.Delete(copy, recursive: true);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task On_SQLite_a_killed_hosts_log_is_read_and_the_database_and_log_do_not_change()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite files.");
        UncomputedPlanTests.UseCard(new UncomputedPlanTests.Getter { Throws = false });
        await using var host = await EditedModel.StartAsync();
        await UncomputedPlanTests.PublishAsync(host, "Kari", "Ola");
        var source = FileOf(host.ConnectionString);
        var wal = source + "-wal";
        Assert.True(new FileInfo(wal).Length > 0, "the host's writes should be in its log");
        var folder = Directory.CreateTempSubdirectory("aronia-check-killed-").FullName;
        try
        {
            var copy = Path.Combine(folder, "site.db");
            File.Copy(source, copy);
            File.Copy(wal, copy + "-wal");
            if (File.Exists(source + "-lock"))
            {
                File.Copy(source + "-lock", copy + "-lock");
            }
            var before = FolderFiles(folder);
            var check = await CheckAsync(host, connectionString: "Data Source=" + copy);
            Assert.True(check.Report.Outcome == DeployCheckOutcome.Ok, check.Text);
            Assert.Equal(2, check.Report.Computed);
            var after = FolderFiles(folder);
            foreach (var (name, hash) in before)
            {
                Assert.Equal(hash, after[name]);
            }
            Assert.Equal(before.Count, after.Keys.Count(n => n != "site.db-shm"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task On_SQLite_a_read_only_folder_with_a_killed_hosts_log_says_to_copy_it()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite files.");
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes.");
        UncomputedPlanTests.UseCard(new UncomputedPlanTests.Getter { Throws = false });
        await using var host = await EditedModel.StartAsync();
        await UncomputedPlanTests.PublishAsync(host, "Kari");
        var source = FileOf(host.ConnectionString);
        var wal = source + "-wal";
        Assert.True(new FileInfo(wal).Length > 0, "the host's writes should be in its log");
        var folder = Directory.CreateTempSubdirectory("aronia-check-readonly-wal-").FullName;
        try
        {
            var copy = Path.Combine(folder, "site.db");
            File.Copy(source, copy);
            File.Copy(wal, copy + "-wal");
            var before = FolderFiles(folder);
            SetReadOnly(folder);
            var check = await CheckAsync(host, connectionString: "Data Source=" + copy);
            Assert.Equal(4, check.Exit);
            Assert.Equal(DeployCheckOutcome.Unchecked, check.Report.Outcome);
            Assert.Contains(check.Report.Unchecked, line => line.Contains("site.db-wal", StringComparison.Ordinal) && line.Contains("can be written", StringComparison.Ordinal));
            Assert.Equal(before, FolderFiles(folder));
        }
        finally
        {
            SetWritable(folder);
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task On_SQLite_a_file_changed_during_an_immutable_read_is_unchecked()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite files.");
        var getter = new UncomputedPlanTests.Getter { Throws = false };
        UncomputedPlanTests.UseCard(getter);
        await using var host = await EditedModel.StartAsync();
        await UncomputedPlanTests.PublishAsync(host, [.. Enumerable.Range(1, 10).Select(i => $"Author {i}")]);
        var folder = Directory.CreateTempSubdirectory("aronia-check-changed-").FullName;
        try
        {
            await using (var source = await TestDb.OpenAsync(host))
            {
                await source.ExecuteAsync("PRAGMA wal_checkpoint(TRUNCATE)");
            }
            var file = Path.Combine(folder, "site.db");
            File.Copy(FileOf(host.ConnectionString), file);
            getter.Delay = TimeSpan.FromMilliseconds(1);
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            getter.Computing = () =>
            {
                entered.Set();
                release.Wait(Ct);
            };

            await using var app = await BuildAppAsync(host, connectionString: "Data Source=" + file);
            var check = Task.Run(() => new DeployCheck(app.Services).RunAsync(null, Ct), Ct);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), Ct), "the check never reached the computed values");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
            release.Set();
            var report = await check;

            Assert.True(report.Outcome == DeployCheckOutcome.Unchecked, SchemaCheckCommand.Text(report));
            Assert.Contains(report.Unchecked, line => line.Contains("changed while the check was reading", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task On_SQLite_a_missing_file_or_folder_is_not_made()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite files.");
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync();
        var folder = Directory.CreateTempSubdirectory("aronia-check-missing-").FullName;
        try
        {
            var missingFile = await CheckAsync(host, connectionString: "Data Source=" + Path.Combine(folder, "site.db"));
            Assert.Equal(0, missingFile.Exit);
            Assert.True(missingFile.Report.Outcome == DeployCheckOutcome.Ok, missingFile.Text);
            Assert.Empty(Directory.EnumerateFiles(folder));

            var nowhere = Path.Combine(folder, "nowhere");
            var missingFolder = await CheckAsync(host, connectionString: "Data Source=" + Path.Combine(nowhere, "site.db"));
            Assert.Equal(0, missingFolder.Exit);
            Assert.True(missingFolder.Report.Outcome == DeployCheckOutcome.Ok, missingFolder.Text);
            Assert.False(Directory.Exists(nowhere));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task On_SQLite_a_replaced_database_ignores_the_old_log_as_startup_does()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite files.");
        UncomputedPlanTests.UseCard(new UncomputedPlanTests.Getter { Throws = false });
        await using var host = await EditedModel.StartAsync();
        await UncomputedPlanTests.PublishAsync(host, "Kari", "Ola", "Per");
        var sourceFile = FileOf(host.ConnectionString);
        var folder = Directory.CreateTempSubdirectory("aronia-check-replaced-").FullName;
        var hostFolder = Directory.CreateTempSubdirectory("aronia-check-replaced-host-").FullName;
        try
        {
            var backup = Path.Combine(folder, "backup.db");
            await using (var source = await TestDb.OpenAsync(host))
            {
                await source.ExecuteAsync($"VACUUM INTO '{backup.Replace("'", "''", StringComparison.Ordinal)}'");
            }
            Assert.Equal((byte)1, (await File.ReadAllBytesAsync(backup, Ct))[18]);
            await UncomputedPlanTests.PublishAsync(host, [.. Enumerable.Range(1, 7).Select(i => $"Extra {i}")]);
            var wal = sourceFile + "-wal";
            Assert.True(new FileInfo(wal).Length > 0, "the old host's writes should be in its log");
            var file = Path.Combine(folder, "site.db");
            File.Move(backup, file);
            File.Copy(wal, file + "-wal");
            var before = FolderFiles(folder);

            var check = await CheckAsync(host, connectionString: "Data Source=" + file);

            Assert.True(check.Report.Outcome == DeployCheckOutcome.Ok, check.Text);
            Assert.Equal(3, check.Report.Computed);
            Assert.Contains(check.Report.Warnings, w => w.Contains("-wal-replaced", StringComparison.Ordinal) && w.Contains("moves that log aside", StringComparison.Ordinal));
            Assert.Equal(before, FolderFiles(folder));

            var hostFile = Path.Combine(hostFolder, "site.db");
            File.Copy(file, hostFile);
            File.Copy(file + "-wal", hostFile + "-wal");
            Assert.Equal(3, await PublishedAuthorsAsync(hostFile));
            Assert.True(File.Exists(hostFile + "-wal-replaced"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(hostFolder, recursive: true);
        }
    }

    [Fact]
    public async Task On_SQLite_a_hot_journal_is_unchecked_and_a_host_rolls_it_back()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite files.");
        UncomputedPlanTests.UseCard(new UncomputedPlanTests.Getter { Throws = false });
        await using var host = await EditedModel.StartAsync();
        await UncomputedPlanTests.PublishAsync(host, "Kari", "Ola", "Per");
        await using (var source = await TestDb.OpenAsync(host))
        {
            await source.ExecuteAsync("PRAGMA wal_checkpoint(TRUNCATE)");
        }
        var folder = Directory.CreateTempSubdirectory("aronia-check-journal-").FullName;
        var hostFolder = Directory.CreateTempSubdirectory("aronia-check-journal-host-").FullName;
        try
        {
            var work = Path.Combine(folder, "work.db");
            File.Copy(FileOf(host.ConnectionString), work);
            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = work, Pooling = false }.ConnectionString))
            {
                await connection.OpenAsync(Ct);
                await using (var pragma = connection.CreateCommand())
                {
                    pragma.CommandText = "PRAGMA journal_mode=DELETE";
                    Assert.Equal("delete", (string?)await pragma.ExecuteScalarAsync(Ct));
                }
                await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(Ct);
                await using (var delete = connection.CreateCommand())
                {
                    delete.Transaction = transaction;
                    delete.CommandText = "DELETE FROM published_documents";
                    await delete.ExecuteNonQueryAsync(Ct);
                }
                var journal = work + "-journal";
                Assert.True(File.Exists(journal) && new FileInfo(journal).Length > 0, "the transaction should have a journal");
                var file = Path.Combine(folder, "site.db");
                var hostFile = Path.Combine(hostFolder, "site.db");
                File.Copy(work, file);
                File.Copy(journal, file + "-journal");
                File.Copy(work, hostFile);
                File.Copy(journal, hostFile + "-journal");
                await transaction.RollbackAsync(Ct);
                File.Delete(work);
            }
            var checkFile = Path.Combine(folder, "site.db");
            var before = FolderFiles(folder);

            var check = await CheckAsync(host, connectionString: "Data Source=" + checkFile);

            Assert.Equal(4, check.Exit);
            Assert.True(check.Report.Outcome == DeployCheckOutcome.Unchecked, check.Text);
            Assert.Contains(check.Report.Unchecked, line => line.Contains("journal", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(before, FolderFiles(folder));
            Assert.Equal(3, await PublishedAuthorsAsync(Path.Combine(hostFolder, "site.db")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(hostFolder, recursive: true);
        }
    }

    [Fact]
    public async Task On_SQLite_a_path_with_percent_question_and_hash_opens_that_file()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite files.");
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Question marks and hashes aren't in Windows paths.");
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync();
        var parent = Directory.CreateTempSubdirectory("aronia-check-uri-").FullName;
        try
        {
            var folder = Path.Combine(parent, "db %41?#");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "site.db");
            await using (var source = await TestDb.OpenAsync(host))
            {
                await source.ExecuteAsync($"VACUUM INTO '{file.Replace("'", "''", StringComparison.Ordinal)}'");
            }
            var before = FolderFiles(folder);

            var check = await CheckAsync(host, connectionString: "Data Source=" + file);

            Assert.True(check.Report.Outcome == DeployCheckOutcome.Ok, check.Text);
            Assert.Equal(SystemSchemaState.Current, check.Report.Database);
            Assert.Equal(before, FolderFiles(folder));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public async Task On_SQLite_a_folder_it_cannot_enter_is_unchecked()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite files.");
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes.");
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync();
        var folder = Directory.CreateTempSubdirectory("aronia-check-denied-").FullName;
        try
        {
            var file = Path.Combine(folder, "site.db");
            await using (var source = await TestDb.OpenAsync(host))
            {
                await source.ExecuteAsync($"VACUUM INTO '{file.Replace("'", "''", StringComparison.Ordinal)}'");
            }
            File.SetUnixFileMode(folder, UnixFileMode.None);

            var check = await CheckAsync(host, connectionString: "Data Source=" + file);

            Assert.Equal(4, check.Exit);
            Assert.True(check.Report.Outcome == DeployCheckOutcome.Unchecked, check.Text);
            Assert.Contains(check.Report.Unchecked, line => line.Contains("folder", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task On_SQLite_a_file_that_is_not_a_database_says_so_without_select_grants()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite files.");
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync();
        var folder = Directory.CreateTempSubdirectory("aronia-check-notdb-").FullName;
        try
        {
            var file = Path.Combine(folder, "site.db");
            await File.WriteAllTextAsync(file, "not a database", Ct);

            var check = await CheckAsync(host, connectionString: "Data Source=" + file);

            Assert.Equal(3, check.Exit);
            Assert.True(check.Report.Outcome == DeployCheckOutcome.Refused, check.Text);
            Assert.Contains("isn't a SQLite database", check.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("SELECT", check.Text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_site_only_host_is_told_the_cms_host_makes_an_empty_database()
    {
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync();
        string connectionString;
        var file = Path.Combine(Path.GetTempPath(), $"aronia-check-site-only-{Guid.NewGuid():N}.db");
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

        var check = await CheckAsync(host, connectionString: connectionString, configuration: new Dictionary<string, string?> { ["Aronia:Roles"] = "site" }, anyRoles: true);

        Assert.Equal(0, check.Exit);
        Assert.Contains(check.Report.Warnings, w => w.Contains("web,worker", StringComparison.Ordinal) || w.Contains("503", StringComparison.Ordinal));
        Assert.DoesNotContain("startup makes it", check.Text, StringComparison.Ordinal);
        Assert.False(File.Exists(file));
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

    /// <summary>Postgres' 28P01 is the sign-in being refused, not the user lacking SELECT: the test server accepts any password.</summary>
    [Fact]
    public async Task A_wrong_password_says_the_database_refused_the_sign_in()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite has no sign-in.");
        UncomputedPlanTests.UseCard(null);
        await using var host = await EditedModel.StartAsync();
        await using var app = await BuildAppAsync(host, more: services => services.AddSingleton<IStorage>(sp =>
        {
            var proxy = DispatchProxy.Create<IStorage, SignInRefusedStorage>();
            ((SignInRefusedStorage)(object)proxy).Inner = sp.GetRequiredService<PostgresStorage>();
            return proxy;
        }));
        using var output = new StringWriter();
        var command = SchemaCheckCommand.Parse(["schema", "check", "--json"])!;
        var exit = await command.RunAsync(app.Services, output, TextWriter.Null, Ct);
        var report = await new DeployCheck(app.Services).RunAsync(null, Ct);
        var text = SchemaCheckCommand.Text(report);

        Assert.Equal(4, exit);
        Assert.Equal(DeployCheckOutcome.Unchecked, report.Outcome);
        Assert.Equal("databaseUnreachable", report.UncheckedReason);
        Assert.Contains("refused the sign-in", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SELECT", text, StringComparison.Ordinal);
        Assert.DoesNotContain("password authentication failed", output.ToString() + text, StringComparison.Ordinal);
    }

    private class SignInRefusedStorage : DispatchProxy
    {
        public IStorage Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IStorage.InspectAsync))
            {
                return ValueTask.FromException<StorageInspection>(new PostgresException("password authentication failed for user \"postgres\"", "FATAL", "FATAL", "28P01"));
            }
            if (targetMethod.Name == nameof(IStorage.IsSignInRefused))
            {
                return Inner.IsSignInRefused((Exception)args![0]!);
            }
            var returnType = targetMethod.ReturnType;
            if (returnType == typeof(ValueTask)) return default(ValueTask);
            if (returnType == typeof(Task)) return Task.CompletedTask;
            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }
    }

    [Theory]
    [InlineData("schema check", true, false, null)]
    [InlineData("schema check --json", true, true, null)]
    [InlineData("schema check --Aronia:Environment=production --environment Staging --json", true, true, null)]
    [InlineData("schema check --jsno", true, false, "Unknown option '--jsno'.")]
    [InlineData("schema check --json --Aronia:Environment=production", true, true, "--json takes no value and goes last.")]
    [InlineData("schema check --json=true", true, false, "--json takes no value; write --json alone.")]
    [InlineData("schema check --JSON", true, false, "Unknown option '--JSON'.")]
    [InlineData("schema check --JSON=true", true, false, "Unknown option '--JSON=true'.")]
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
