using Microsoft.Extensions.DependencyInjection;
using Aronia.Hosting;
using Aronia.Storage;

namespace Aronia.Postgres;

public static class AroniaBuilderExtensions
{
    /// <summary>Stores content in PostgreSQL 18+.</summary>
    public static AroniaBuilder UsePostgres(this AroniaBuilder builder, string connectionString, Action<PostgresStorageOptions>? configure = null)
    {
        var options = new PostgresStorageOptions { ConnectionString = connectionString };
        configure?.Invoke(options);
        options.Validate();
        if (builder.Services.Any(d => d.ServiceType == typeof(IStorage)) && !builder.Services.Any(d => d.ServiceType == typeof(PostgresStorageOptions)))
        {
            throw new InvalidOperationException("Aronia: a host has one storage, and UsePostgres was called after another provider. Call one of them.");
        }
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<PostgresStorage>();
        builder.Services.AddSingleton<IStorage>(sp => sp.GetRequiredService<PostgresStorage>());
        builder.Services.AddSingleton<IWakeSignals, PostgresWakeSignals>();
        return builder;
    }
}
