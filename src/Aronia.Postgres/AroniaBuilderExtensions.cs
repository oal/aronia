using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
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
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IUnencryptedConnections, PostgresConnections>());
        return builder;
    }
}

/// <summary>The database's servers, where the connection string doesn't require TLS: <c>Prefer</c>, Npgsql's default, goes on without it.</summary>
internal sealed class PostgresConnections(PostgresStorageOptions options) : IUnencryptedConnections
{
    public IEnumerable<UnencryptedConnection> Find()
    {
        var connection = new NpgsqlConnectionStringBuilder(options.ConnectionString);
        if (connection.SslMode is not (SslMode.Disable or SslMode.Allow or SslMode.Prefer))
        {
            return [];
        }
        // Several servers are separated by commas, each with a port of its own or none; a path (or @name) is a Unix socket.
        return (connection.Host ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(h => h[0] is not ('/' or '@'))
            .Select(h => new UnencryptedConnection("the Postgres connection string's SSL Mode", HostOf(h), SiteOnly: true));
    }

    private static string HostOf(string server) =>
        server.StartsWith('[') ? server[1..Math.Max(1, server.IndexOf(']', StringComparison.Ordinal))]
        : server.IndexOf(':', StringComparison.Ordinal) is > 0 and var colon && colon == server.LastIndexOf(':') ? server[..colon]
        : server;
}
