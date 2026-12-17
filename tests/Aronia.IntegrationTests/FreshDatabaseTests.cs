using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Microsoft.AspNetCore.DataProtection;
using Aronia.Admin;
using Aronia.AspNetCore;
using Aronia.Blobs.S3;
using Aronia.Postgres;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>A host's first start on an empty database: nothing it starts reads the system schema before it is migrated.</summary>
public sealed class FreshDatabaseTests
{
    [Fact]
    public async Task The_first_start_on_an_empty_database_logs_no_errors()
    {
        var server = await AroniaPostgres.GetSharedAsync();
        var name = "aronia_fresh_" + Guid.NewGuid().ToString("N")[..16];
        await using (var admin = new NpgsqlConnection(server.AdminConnectionString))
        {
            await admin.OpenAsync(TestContext.Current.CancellationToken);
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin);
            await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        try
        {
            var logged = new ConcurrentQueue<string>();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Error).AddProvider(new Collecting(logged));
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Aronia:Environment"] = "development", ["Aronia:Roles"] = "web" });
            builder.AddAronia(cms => cms.UsePostgres(new NpgsqlConnectionStringBuilder(server.AdminConnectionString) { Database = name }.ConnectionString)
                .AddContentModel<TestModel.TestModel>().AddSite<MainSite>());
            await using (var app = builder.Build())
            {
                app.MapAronia();
                await app.StartAsync(TestContext.Current.CancellationToken);
                // Data Protection read the key ring when it started, after the migrations; a protect works.
                var protector = app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test");
                Assert.Equal("hello", protector.Unprotect(protector.Protect("hello")));
                await app.StopAsync(TestContext.Current.CancellationToken);
            }
            Assert.Empty(logged);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(server.AdminConnectionString);
            await admin.OpenAsync(TestContext.Current.CancellationToken);
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_template_database_is_made_for_a_host_whose_blob_store_is_set_up_in_its_configuration()
    {
        var server = await AroniaPostgres.GetSharedAsync();
        // A hash of its own, so this test makes the template instead of finding another test's.
        var model = new ContentModel(TestModel.TestModel.Model.ManifestJson, "sha256:" + Guid.NewGuid().ToString("N"), TestModel.TestModel.Model.Types, TestModel.TestModel.Model.Sites);
        await using var database = await server.CreateDatabaseAsync(model, cms => cms.AddContentModel<TestModel.TestModel>().AddSite<MainSite>().UseS3Blobs(),
            TestContext.Current.CancellationToken);
        Assert.StartsWith("aronia_test_", database.Name, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_template_database_is_made_for_a_host_with_sign_in_and_the_admin()
    {
        // Whichever test comes first makes the template, so every test's modules have to start there.
        var server = await AroniaPostgres.GetSharedAsync();
        var model = new ContentModel(TestModel.TestModel.Model.ManifestJson, "sha256:" + Guid.NewGuid().ToString("N"), TestModel.TestModel.Model.Types, TestModel.TestModel.Model.Sites);
        await using var database = await server.CreateDatabaseAsync(model, cms => cms.AddContentModel<TestModel.TestModel>().AddSite<MainSite>().AddAdmin(),
            TestContext.Current.CancellationToken);
        Assert.StartsWith("aronia_test_", database.Name, StringComparison.Ordinal);
    }

    private sealed class Collecting(ConcurrentQueue<string> logged) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, logged);

        public void Dispose()
        {
        }

        private sealed class Logger(string category, ConcurrentQueue<string> logged) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    logged.Enqueue($"{category}: {formatter(state, exception)} {exception?.Message}");
                }
            }
        }
    }
}
