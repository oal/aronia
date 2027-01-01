using System.Net;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.SchemaCheck.Model;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// <c>dotnet Site.dll schema check</c> (docs/spec/04-schema.md#checking-before-a-deploy) as a process: the sample host's own program, unchanged,
/// beside the database of a running host, read by its exit code and its two streams.
/// </summary>
public sealed class SchemaCheckProgramTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_sample_host_checks_the_schema_and_exits_without_serving()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        var copy = Path.Combine(Path.GetTempPath(), $"aronia-check-{Guid.NewGuid():N}.db");
        var blobs = Path.Combine(Path.GetTempPath(), $"aronia-check-blobs-{Guid.NewGuid():N}");
        var database = host.ConnectionString;
        var env = new Dictionary<string, string?> { ["Blobs__Root"] = blobs };
        try
        {
            if (SqliteTestStorage.Selected)
            {
                // The host's process has the file, so the check says to copy it or stop the host.
                var file = new SqliteConnectionStringBuilder(database).DataSource;
                var locked = await RunAsync(SampleDll, Sample, "Data Source=" + file, "--json", env);
                Assert.True(locked.Exit == 4, locked.ToString());
                Assert.Equal("databaseLocked", (string?)locked.Envelope()["error"]!["reason"]);
                Assert.Contains("copy", (string?)locked.Envelope()["error"]!["message"], StringComparison.OrdinalIgnoreCase);

                await using var source = await TestDb.OpenAsync(host);
                await source.ExecuteAsync($"VACUUM INTO '{copy}'");
                database = "Data Source=" + copy;
            }

            var ok = await RunAsync(SampleDll, Sample, database, "--json", env);
            Assert.True(ok.Exit == 0, ok.ToString());
            // Standard output is the report and nothing else.
            Assert.Single(ok.Out.Trim().Split('\n'));
            Assert.Equal("ok", (string?)ok.Envelope()["data"]!["outcome"]);
            Assert.DoesNotContain("Now listening", ok.Out + ok.Error, StringComparison.Ordinal);
            Assert.False(Directory.Exists(blobs), "the check made the blob folder");

            var mistyped = await RunAsync(SampleDll, Sample, database, "--jsno", env);
            Assert.True(mistyped.Exit == 1, mistyped.ToString());
            Assert.Contains("Unknown option '--jsno'", mistyped.Error, StringComparison.Ordinal);

            // A database a newer build upgraded is refused, as that build's startup would be.
            await using (var newer = SqliteTestStorage.Selected ? null : await TestDb.OpenAsync(host))
            {
                if (newer is not null)
                {
                    await newer.ExecuteAsync("INSERT INTO aronia.system_migrations (version, name) VALUES (9999, '9999_later')");
                }
                else
                {
                    await using var connection = new SqliteConnection($"Data Source={copy};Pooling=False");
                    await connection.OpenAsync(Ct);
                    await using var command = connection.CreateCommand();
                    command.CommandText = "PRAGMA user_version = 9999";
                    await command.ExecuteNonQueryAsync(Ct);
                }
            }
            var refused = await RunAsync(SampleDll, Sample, database, null, env);
            Assert.True(refused.Exit == 3, refused.ToString());
            Assert.StartsWith("Schema check: the deploy would be refused", refused.Out, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(copy);
            File.Delete(copy + "-lock");
            File.Delete(copy + "-wal");
            File.Delete(copy + "-shm");
            if (Directory.Exists(blobs))
            {
                Directory.Delete(blobs, recursive: true);
            }
        }
    }

    [Fact]
    public async Task A_schema_check_starts_no_jit_profile()
    {
        await using var host = await AroniaTestHost.StartAsync<SlowModel>(cms => cms.AddSite<MainSite>());
        var jit = Path.Combine(Path.GetTempPath(), $"aronia-check-jit-{Guid.NewGuid():N}");
        var copy = Path.Combine(Path.GetTempPath(), $"aronia-check-jit-db-{Guid.NewGuid():N}.db");
        var database = host.ConnectionString;
        try
        {
            if (SqliteTestStorage.Selected)
            {
                await using var source = await TestDb.OpenAsync(host);
                await source.ExecuteAsync($"VACUUM INTO '{copy}'");
                database = "Data Source=" + copy;
            }
            var check = await RunAsync(SlowDll, Slow, database, "--json", new Dictionary<string, string?> { ["ARONIA_JIT_PROFILE"] = jit });
            Assert.True(check.Exit == 0, check.ToString());
            Assert.False(Directory.Exists(jit), "schema check made a JIT profile folder");
        }
        finally
        {
            File.Delete(copy);
            File.Delete(copy + "-lock");
            File.Delete(copy + "-wal");
            File.Delete(copy + "-shm");
            if (Directory.Exists(jit))
            {
                Directory.Delete(jit, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Configuration_errors_are_reported_with_exit_one_without_a_stack_trace_or_password()
    {
        var database = "Data Source=" + Path.Combine(Path.GetTempPath(), $"aronia-check-config-{Guid.NewGuid():N}.db");
        var production = new Dictionary<string, string?> { ["ASPNETCORE_ENVIRONMENT"] = "Production" };
        var json = await RunAsync(SampleDll, Sample, database, "--json", production);
        Assert.Equal(1, json.Exit);
        Assert.True(json.Out.Trim().Length > 0, json.ToString());
        var envelope = json.Envelope();
        Assert.False((bool)envelope["ok"]!);
        Assert.Equal("usage", (string?)envelope["error"]!["code"]);
        Assert.Equal("invalidConfiguration", (string?)envelope["error"]!["reason"]);
        Assert.Contains("Aronia:Identity:Issuer", (string?)envelope["error"]!["message"], StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", json.Out + json.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", json.Out + json.Error, StringComparison.Ordinal);

        var text = await RunAsync(SampleDll, Sample, database, null, production);
        Assert.Equal(1, text.Exit);
        Assert.Equal("", text.Out.Trim());
        Assert.Contains("Aronia:Identity:Issuer", text.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", text.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", text.Error, StringComparison.Ordinal);

        const string Secret = "s3cret-password-value";
        var malformed = new Dictionary<string, string?>
        {
            ["ConnectionStrings__aronia"] = $"Host=127.0.0.1;Password={Secret};NotAKey=1",
        };
        var bad = await RunAsync(SampleDll, Sample, "", "--json", malformed);
        Assert.Equal(1, bad.Exit);
        Assert.False((bool)bad.Envelope()["ok"]!);
        Assert.Equal("invalidConfiguration", (string?)bad.Envelope()["error"]!["reason"]);
        Assert.Contains("connection string is invalid", (string?)bad.Envelope()["error"]!["message"], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Secret, bad.Out + bad.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", bad.Out + bad.Error, StringComparison.Ordinal);

        var badText = await RunAsync(SampleDll, Sample, "", null, malformed);
        Assert.Equal(1, badText.Exit);
        Assert.Equal("", badText.Out.Trim());
        Assert.Contains("connection string is invalid", badText.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Secret, badText.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", badText.Error, StringComparison.Ordinal);

        // The site's own configuration code threw while adding Aronia, before the host was built.
        var empty = await RunAsync(SampleDll, Sample, "", "--json", new Dictionary<string, string?> { ["ConnectionStrings__aronia"] = "" });
        Assert.Equal(1, empty.Exit);
        Assert.False((bool)empty.Envelope()["ok"]!);
        Assert.Equal("invalidConfiguration", (string?)empty.Envelope()["error"]!["reason"]);
        Assert.Contains("connection string is empty", (string?)empty.Envelope()["error"]!["message"], StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", empty.Out + empty.Error, StringComparison.Ordinal);

        // A site's own configuration exception keeps its message: only a connection string that failed to parse gets that blame.
        var own = await RunAsync(SlowDll, Slow, "", "--json", new Dictionary<string, string?> { ["ARONIA_TEST_CONFIG_THROW"] = "1" });
        Assert.Equal(1, own.Exit);
        Assert.False((bool)own.Envelope()["ok"]!);
        Assert.Equal("invalidConfiguration", (string?)own.Envelope()["error"]!["reason"]);
        Assert.Contains("site setting is bad", (string?)own.Envelope()["error"]!["message"], StringComparison.Ordinal);
        Assert.DoesNotContain("connection string is invalid", (string?)own.Envelope()["error"]!["message"], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("   at ", own.Out + own.Error, StringComparison.Ordinal);

        var emptyBlobs = await RunAsync(SlowDll, Slow, "Data Source=" + Path.Combine(Path.GetTempPath(), $"aronia-check-empty-blobs-{Guid.NewGuid():N}.db"), "--json",
            new Dictionary<string, string?> { ["ARONIA_TEST_EMPTY_BLOBS"] = "1" });
        Assert.Equal(1, emptyBlobs.Exit);
        Assert.False((bool)emptyBlobs.Envelope()["ok"]!);
        Assert.Equal("invalidConfiguration", (string?)emptyBlobs.Envelope()["error"]!["reason"]);
        Assert.Contains("root", (string?)emptyBlobs.Envelope()["error"]!["message"], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("connection string is invalid", (string?)emptyBlobs.Envelope()!["error"]!["message"]!.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MapAronia_maps_and_resolves_nothing_during_the_check_and_still_chains()
    {
        await using var host = await AroniaTestHost.StartAsync<SlowModel>(cms => cms.AddSite<MainSite>());
        var env = new Dictionary<string, string?>
        {
            ["ARONIA_TEST_ENDPOINT_MUST_NOT_RESOLVE"] = "1",
            ["ARONIA_TEST_HOSTED_BEFORE_MUST_NOT_RESOLVE"] = "1",
            ["ARONIA_TEST_HOSTED_SERVICE_MUST_NOT_RESOLVE"] = "1",
        };
        var check = await RunAsync(SlowDll, Slow, host.ConnectionString, "--json", env);
        Assert.True(check.Exit == 0, check.ToString());
        Assert.Equal("ok", (string?)check.Envelope()["data"]!["outcome"]);
    }

    [Fact]
    public async Task A_lifetime_registered_after_AddAronia_still_runs_the_check_before_hosted_services()
    {
        await using var host = await AroniaTestHost.StartAsync<SlowModel>(cms => cms.AddSite<MainSite>());
        var env = new Dictionary<string, string?>
        {
            ["ARONIA_TEST_ENDPOINT_MUST_NOT_RESOLVE"] = "1",
            ["ARONIA_TEST_HOSTED_BEFORE_MUST_NOT_RESOLVE"] = "1",
            ["ARONIA_TEST_HOSTED_SERVICE_MUST_NOT_RESOLVE"] = "1",
            ["ARONIA_TEST_LIFETIME_AFTER"] = "1",
        };
        var check = await RunAsync(SlowDll, Slow, host.ConnectionString, "--json", env);
        Assert.True(check.Exit == 0, check.ToString());
        Assert.Equal("ok", (string?)check.Envelope()["data"]!["outcome"]);
        Assert.DoesNotContain("Now listening", check.Out + check.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_site_that_never_calls_MapAronia_still_checks_from_the_host_lifetime()
    {
        await using var host = await AroniaTestHost.StartAsync<SlowModel>(cms => cms.AddSite<MainSite>());
        var env = new Dictionary<string, string?>
        {
            ["ARONIA_TEST_HOSTED_BEFORE_MUST_NOT_RESOLVE"] = "1",
            ["ARONIA_TEST_HOSTED_SERVICE_MUST_NOT_RESOLVE"] = "1",
            ["ARONIA_TEST_SKIP_MAP"] = "1",
        };
        var check = await RunAsync(SlowDll, Slow, host.ConnectionString, "--json", env);
        Assert.True(check.Exit == 0, check.ToString());
        Assert.Equal("ok", (string?)check.Envelope()["data"]!["outcome"]);
        Assert.DoesNotContain("Now listening", check.Out + check.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_check_that_reaches_host_startup_ends_with_an_error_instead_of_serving()
    {
        await using var host = await AroniaTestHost.StartAsync<SlowModel>(cms => cms.AddSite<MainSite>());
        var env = new Dictionary<string, string?>
        {
            ["ARONIA_TEST_HOSTED_BEFORE_MUST_NOT_RESOLVE"] = "1",
            ["ARONIA_TEST_HOSTED_SERVICE_MUST_NOT_RESOLVE"] = "1",
            ["ARONIA_TEST_LIFETIME_AFTER"] = "1",
            ["ARONIA_TEST_SKIP_MAP"] = "1",
        };
        var run = await RunAsync(SlowDll, Slow, host.ConnectionString, "--json", env);
        Assert.True(run.Exit == 1, run.ToString());
        Assert.DoesNotContain("Now listening", run.Out + run.Error, StringComparison.Ordinal);
        var envelope = run.Envelope();
        Assert.False((bool)envelope["ok"]!);
        Assert.Contains("schema check", (string?)envelope["error"]!["message"], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_blob_folder_that_cannot_be_made_is_warned_and_a_missing_one_that_can_is_not_made()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses a path on /proc.");
        var database = "Data Source=" + Path.Combine(Path.GetTempPath(), $"aronia-check-blobs-{Guid.NewGuid():N}.db");
        var refused = await RunAsync(SlowDll, Slow, database, "--json", new Dictionary<string, string?> { ["ARONIA_TEST_BLOBS_ROOT"] = "/proc/nope/blobs" });
        Assert.True(refused.Exit == 0, refused.ToString());
        var warnings = refused.Envelope()["meta"]!["warnings"]!.AsArray().Select(w => (string)w!).ToList();
        Assert.Contains(warnings, w => w.Contains("/proc/nope/blobs", StringComparison.Ordinal));

        var missing = Path.Combine(Path.GetTempPath(), $"aronia-check-blobs-{Guid.NewGuid():N}", "blobs");
        var fine = await RunAsync(SlowDll, Slow, database, "--json", new Dictionary<string, string?> { ["ARONIA_TEST_BLOBS_ROOT"] = missing });
        Assert.True(fine.Exit == 0, fine.ToString());
        Assert.DoesNotContain(fine.Envelope()["meta"]!["warnings"]!.AsArray(), w => ((string)w!).Contains(missing, StringComparison.Ordinal));
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public async Task A_configuration_failure_before_Aronia_is_added_skips_hosted_services_and_reports()
    {
        var env = new Dictionary<string, string?>
        {
            ["ARONIA_TEST_ENDPOINT_MUST_NOT_RESOLVE"] = "1",
            ["ARONIA_TEST_HOSTED_SERVICE_MUST_NOT_RESOLVE"] = "1",
        };
        var run = await RunAsync(SlowDll, Slow, "", "--json", env);
        Assert.Equal(1, run.Exit);
        Assert.False((bool)run.Envelope()["ok"]!);
        Assert.Equal("invalidConfiguration", (string?)run.Envelope()["error"]!["reason"]);
        Assert.Contains("ConnectionStrings:aronia", (string?)run.Envelope()["error"]!["message"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("INT")]
    [InlineData("TERM")]
    public async Task A_cancelled_check_stops_promptly_with_exit_130(string signal)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Sends SIGINT and SIGTERM with kill.");
        await using var host = await AroniaTestHost.StartAsync<SlowModel>(cms => cms.AddSite<MainSite>());
        for (var i = 1; i <= 30; i++)
        {
            var created = await PostAsync(host.Authoring, "entries", new JsonObject
            {
                ["type"] = "item", ["site"] = "main", ["fields"] = new JsonObject { ["name"] = $"Item {i}" },
            }, HttpStatusCode.Created);
            var id = (string)created!["entry"]!["id"]!;
            await PostAsync(host.Authoring, $"entries/{id}/publish", null, HttpStatusCode.OK);
        }
        var copy = Path.Combine(Path.GetTempPath(), $"aronia-check-slow-{Guid.NewGuid():N}.db");
        var database = host.ConnectionString;
        try
        {
            if (SqliteTestStorage.Selected)
            {
                await using var source = await TestDb.OpenAsync(host);
                await source.ExecuteAsync($"VACUUM INTO '{copy}'");
                database = "Data Source=" + copy;
            }
            var marker = Path.Combine(Path.GetTempPath(), $"aronia-check-marker-{Guid.NewGuid():N}");
            var env = new Dictionary<string, string?>
            {
                ["ARONIA_TEST_SLOW_GETTER_MS"] = "500",
                ["ARONIA_TEST_SLOW_MARKER"] = marker,
            };
            using var process = Start(SlowDll, Slow, database, ["--json"], env);
            var output = process.StandardOutput.ReadToEndAsync(Ct);
            var error = process.StandardError.ReadToEndAsync(Ct);
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (!File.Exists(marker))
                {
                    Assert.True(DateTime.UtcNow < deadline, "the check never reached the slow getter");
                    await Task.Delay(25, Ct);
                }
                using (var kill = Process.Start(new ProcessStartInfo("kill", $"-{signal} {process.Id}"))!)
                {
                    await kill.WaitForExitAsync(Ct);
                }
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(limit.Token);
                var run = new Run(process.ExitCode, await output, await error);
                Assert.True(run.Exit == 130, run.ToString());
                Assert.False((bool)run.Envelope()["ok"]!);
                Assert.Equal("cancelled", (string?)run.Envelope()["error"]!["code"]);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
                File.Delete(marker);
            }
        }
        finally
        {
            File.Delete(copy);
            File.Delete(copy + "-lock");
            File.Delete(copy + "-wal");
            File.Delete(copy + "-shm");
        }
    }

    private static async Task<JsonObject?> PostAsync(HttpClient client, string url, JsonObject? body, HttpStatusCode expected)
    {
        using var content = body is null ? null : new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(url, content, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {text}");
        return text.Length == 0 ? null : JsonNode.Parse(text)!.AsObject();
    }

    private sealed record Run(int Exit, string Out, string Error)
    {
        public JsonObject Envelope() => JsonNode.Parse(Out.Trim())!.AsObject();

        public override string ToString() => $"exit {Exit}\nstdout: {Out}\nstderr: {Error}";
    }

    private static string Sample => Repo.PathOf("samples", "Example.Cms");

    private static string Slow => Repo.PathOf("tests", "Aronia.SchemaCheck.Host");

    private static string SampleDll => Path.Combine(Sample, "bin", Configuration, "net10.0", "Example.Cms.dll");

    private static string SlowDll => Path.Combine(Slow, "bin", Configuration, "net10.0", "Aronia.SchemaCheck.Host.dll");

    private static string Configuration => new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;

    private static Process Start(string dll, string workingDirectory, string database, string[] options, IReadOnlyDictionary<string, string?>? env = null)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in (string[])[dll, "schema", "check", .. options])
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        if (database.Length > 0)
        {
            start.Environment["ConnectionStrings__aronia"] = database;
        }
        else
        {
            start.Environment.Remove("ConnectionStrings__aronia");
        }
        foreach (var (key, value) in env ?? new Dictionary<string, string?>())
        {
            if (value is null)
            {
                start.Environment.Remove(key);
            }
            else
            {
                start.Environment[key] = value;
            }
        }
        return Process.Start(start)!;
    }

    private static async Task<Run> RunAsync(string dll, string workingDirectory, string database, string? option, IReadOnlyDictionary<string, string?>? env = null)
    {
        using var process = Start(dll, workingDirectory, database, option is null ? [] : [option], env);
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var error = process.StandardError.ReadToEndAsync(Ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        return new Run(process.ExitCode, await output, await error);
    }
}
