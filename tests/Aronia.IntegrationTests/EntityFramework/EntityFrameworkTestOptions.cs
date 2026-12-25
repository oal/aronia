using Aronia.EntityFrameworkCore;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Aronia.IntegrationTests;

/// <summary>
/// Every test DbContext's options: a test process makes a host per test and so a service provider per schema registry,
/// which is more than EF's advisory limit of twenty for one process. The warning is about an app's options, not about
/// these separate hosts.
/// </summary>
internal static class EntityFrameworkTestOptions
{
    public static DbContextOptions<T> For<T>(AroniaTestHost host) where T : DbContext
    {
        var builder = new DbContextOptionsBuilder<T>();
        if (SqliteTestStorage.Selected)
        {
            // The app's file beside the host's own.
            builder.UseSqlite(AppConnectionString(host), x => x.UseAronia(host.Services));
        }
        else
        {
            builder.UseNpgsql(host.ConnectionString, x => x.UseAronia(host.Services));
        }
        builder.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        return builder.Options;
    }

    private static string AppConnectionString(AroniaTestHost host) =>
        $"Data Source={new SqliteConnectionStringBuilder(host.ConnectionString).DataSource}.app.db";
}
