using System.Reflection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Aronia.Storage;

namespace Aronia.Postgres;

/// <summary>
/// Applies the embedded, numbered SQL migrations of the system schema at startup. Forward-only; each runs in its
/// own transaction; a session-level advisory lock lets many replicas start at once. The first is a baseline: it makes a new database, and one
/// that has what it was squashed from has its number recorded already. A database with a migration this build
/// doesn't know was upgraded by a newer version: <see cref="NewerDatabase"/> says whether to start on it. Under the same lock, an
/// event log from another server gets ids this one can go on from (<see cref="MovedEventLog"/>).
/// </summary>
internal sealed partial class Migrator(NpgsqlDataSource dataSource, string schema, NewerDatabase newer, ILogger logger)
{
    private const string Prefix = "Aronia.Postgres.Migrations.";

    public static IReadOnlyList<(int Version, string Name, string Sql)> Migrations { get; } = Load();

    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var lockKey = LockKey("aronia:migrate:" + schema);
        await ExecuteAsync(connection, null, $"SELECT pg_advisory_lock({lockKey})", cancellationToken).ConfigureAwait(false);
        try
        {
            // Under the lock, as a newer version may be at it right now, and before anything is written.
            var applied = await AppliedAsync(connection, cancellationToken).ConfigureAwait(false);
            Check(connection, applied);

            await ExecuteAsync(connection, null, $"""
                CREATE SCHEMA IF NOT EXISTS "{schema}";
                CREATE TABLE IF NOT EXISTS "{schema}".system_migrations (
                    version     integer PRIMARY KEY,
                    name        text NOT NULL,
                    applied_at  timestamptz NOT NULL DEFAULT now()
                );
                """, cancellationToken).ConfigureAwait(false);

            foreach (var (version, name, sql) in Migrations)
            {
                if (applied.ContainsKey(version))
                {
                    continue;
                }
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, transaction, $"SET LOCAL search_path TO \"{schema}\"", cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, transaction, sql, cancellationToken).ConfigureAwait(false);
                await using (var insert = new NpgsqlCommand($"INSERT INTO \"{schema}\".system_migrations (version, name) VALUES ($1, $2)", connection, transaction))
                {
                    insert.Parameters.Add(new NpgsqlParameter { Value = version });
                    insert.Parameters.Add(new NpgsqlParameter { Value = name });
                    await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            if (await MovedEventLog.RenumberAsync(connection, cancellationToken).ConfigureAwait(false) is { } moved)
            {
                LogMoved(logger, schema, moved.Events, moved.Consumers);
            }
        }
        finally
        {
            await ExecuteAsync(connection, null, $"SELECT pg_advisory_unlock({lockKey})", CancellationToken.None).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The event log in schema {Schema} came from another Postgres server. Its {Events} events were numbered again, and its {Consumers} consumers go on where they were")]
    private static partial void LogMoved(ILogger logger, string schema, long events, long consumers);

    /// <summary>Whether the database has every migration this build knows. It only reads, so a site-only host's user may ask.</summary>
    public async Task<bool> IsMigratedAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var applied = await AppliedAsync(connection, cancellationToken).ConfigureAwait(false);
        Check(connection, applied);
        return Migrations.All(m => applied.ContainsKey(m.Version));
    }

    /// <summary>The same, telling a database Aronia has made nothing in from one that lacks migrations. It only reads.</summary>
    public async Task<SystemSchemaState?> InspectAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var applied = await AppliedAsync(connection, cancellationToken).ConfigureAwait(false);
        Check(connection, applied);
        return applied.Count == 0 ? SystemSchemaState.Empty
            : Unknown(applied).Count > 0 ? SystemSchemaState.Newer
            : Migrations.All(m => applied.ContainsKey(m.Version)) ? SystemSchemaState.Current : SystemSchemaState.Older;
    }

    /// <summary>What <c>aronia doctor</c> says when the database has migrations this build doesn't know.</summary>
    public async Task<StorageFinding?> FindNewerAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var unknown = Unknown(await AppliedAsync(connection, cancellationToken).ConfigureAwait(false));
        return unknown.Count > 0 ? NewerDatabase.Finding(unknown, Migrations[^1].Name) : null;
    }

    private void Check(NpgsqlConnection connection, SortedDictionary<int, string> applied)
    {
        if (Unknown(applied) is { Count: > 0 } unknown)
        {
            newer.Check(connection.Database, unknown, Migrations[^1].Name);
        }
        else if (applied.Count > 0 && !applied.ContainsKey(Migrations[0].Version))
        {
            throw NewerDatabase.TooOld(connection.Database, applied.Last().Value, Migrations[0].Name);
        }
    }

    /// <summary>What a newer version applied. Those before the baseline are what it was squashed from.</summary>
    private static List<string> Unknown(SortedDictionary<int, string> applied) =>
        [.. applied.Where(a => a.Key > Migrations[0].Version && Migrations.All(m => m.Version != a.Key)).Select(a => a.Value)];

    /// <summary>The migrations the database has recorded, by version; none where it has no system schema yet.</summary>
    private async Task<SortedDictionary<int, string>> AppliedAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var applied = new SortedDictionary<int, string>();
        await using (var exists = new NpgsqlCommand("SELECT to_regclass($1) IS NOT NULL", connection))
        {
            exists.Parameters.Add(new NpgsqlParameter { Value = $"\"{schema}\".system_migrations" });
            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                return applied;
            }
        }
        await using var command = new NpgsqlCommand($"SELECT version, name FROM \"{schema}\".system_migrations", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            applied.Add(reader.GetInt32(0), reader.GetString(1));
        }
        return applied;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken cancellationToken)
    {
        // No time limit: a migration that derives rows again takes as long as the database is large, and one cut off is
        // rolled back, so the host would fail the same way at every start.
        await using var command = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static List<(int, string, string)> Load()
    {
        var assembly = typeof(Migrator).Assembly;
        var result = new List<(int, string, string)>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal)))
        {
            var name = resource[Prefix.Length..^4];
            var version = int.Parse(name.AsSpan(0, name.IndexOf('_')), System.Globalization.CultureInfo.InvariantCulture);
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            result.Add((version, name, reader.ReadToEnd()));
        }
        result.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        if (result.Select(m => m.Item1).Distinct().Count() != result.Count)
        {
            throw new InvalidOperationException("Two system migrations share a number.");
        }
        return result;
    }

    /// <summary>A stable 64-bit advisory lock key from a name (FNV-1a).</summary>
    internal static long LockKey(string name)
    {
        unchecked
        {
            var hash = 14695981039346656037UL;
            foreach (var c in name)
            {
                hash = (hash ^ c) * 1099511628211UL;
            }
            return (long)hash;
        }
    }
}
