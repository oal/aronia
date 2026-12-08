using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Microsoft.AspNetCore.DataProtection;
using Aronia.AspNetCore;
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
