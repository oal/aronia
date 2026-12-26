using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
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
        var database = host.ConnectionString;
        try
        {
            if (SqliteTestStorage.Selected)
            {
                // The host's process has the file, so the check says to copy it or stop the host.
                var file = new SqliteConnectionStringBuilder(database).DataSource;
                var locked = await RunAsync("Data Source=" + file, "--json");
                Assert.True(locked.Exit == 4, locked.ToString());
                Assert.Equal("databaseLocked", (string?)locked.Envelope()["error"]!["reason"]);
                Assert.Contains("copy", (string?)locked.Envelope()["error"]!["message"], StringComparison.OrdinalIgnoreCase);

                await using var source = await TestDb.OpenAsync(host);
                await source.ExecuteAsync($"VACUUM INTO '{copy}'");
                database = "Data Source=" + copy;
            }

            var ok = await RunAsync(database, "--json");
            Assert.True(ok.Exit == 0, ok.ToString());
            // Standard output is the report and nothing else.
            Assert.Single(ok.Out.Trim().Split('\n'));
            Assert.Equal("ok", (string?)ok.Envelope()["data"]!["outcome"]);
            Assert.DoesNotContain("Now listening", ok.Out + ok.Error, StringComparison.Ordinal);

            var mistyped = await RunAsync(database, "--jsno");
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
            var refused = await RunAsync(database);
            Assert.True(refused.Exit == 3, refused.ToString());
            Assert.StartsWith("Schema check: the deploy would be refused", refused.Out, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(copy);
            File.Delete(copy + "-lock");
            File.Delete(copy + "-wal");
            File.Delete(copy + "-shm");
        }
    }

    private sealed record Run(int Exit, string Out, string Error)
    {
        public JsonObject Envelope() => JsonNode.Parse(Out.Trim())!.AsObject();
    }

    private static async Task<Run> RunAsync(string database, params string[] options)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var sample = Repo.PathOf("samples", "Example.Cms");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = sample,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in (string[])[Path.Combine(sample, "bin", configuration, "net10.0", "Example.Cms.dll"), "schema", "check", .. options])
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["ConnectionStrings__aronia"] = database;

        using var process = Process.Start(start)!;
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
