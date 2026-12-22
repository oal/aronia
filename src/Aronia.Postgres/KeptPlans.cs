using System.Collections.Concurrent;
using Npgsql;

namespace Aronia.Postgres;

/// <summary>
/// Query API lookups whose plan the server keeps per connection instead of making it again for every read
/// (docs/spec/02-architecture.md#kept-plans): the statement is prepared, and one plan made without looking at the values
/// (<c>plan_cache_mode = force_generic_plan</c>, for the statement only) serves them all.
/// <para>
/// Only for statements that find rows by key (a path, entry ids) whatever the values. A listing, a search and
/// anything with a <c>LIMIT</c> from the caller are planned with their values: a plan made without them read up to 1 500 times as
/// much on 100 000 pages. And only for statements whose text is always the same, so a connection holds a handful: a prepared statement stays on its
/// connection until that closes. One written after the fields a request selects isn't kept, nor is a preview stack's, which names its layers.
/// </para>
/// </summary>
internal sealed class KeptPlans(bool enabled, bool choosesMode)
{
    /// <summary>
    /// Settings for the batch's own transaction, so nothing else on the connection runs with them. (<c>SET LOCAL</c> would
    /// log a warning outside a transaction block.) No sequential scans: while a site is small one looks cheapest, and the plan
    /// is kept as its tables grow, until Postgres next analyzes them.
    /// </summary>
    internal const string Generic = "SELECT set_config('plan_cache_mode', 'force_generic_plan', true), set_config('enable_seqscan', 'off', true)";

    /// <summary>Prepares nothing.</summary>
    public static readonly KeptPlans None = new(enabled: false, choosesMode: false);

    private readonly ConcurrentDictionary<string, long> _lastRead = new(StringComparer.Ordinal);
    private volatile bool _pooler;

    /// <summary>False: no statement is prepared (<see cref="PostgresStorageOptions.PrepareStatements"/>, or a pooler was found).</summary>
    public bool Enabled => enabled && !_pooler;

    /// <summary>False: the connection string sets <c>plan_cache_mode</c>, and statements are planned as it says.</summary>
    public bool ChoosesMode => choosesMode;

    /// <summary>
    /// Prepares nothing from the first connection that goes through a pooler. One that hands out its servers by transaction can run a prepared
    /// statement on a server that has another under its name, and answer with that one's rows. It is told by the process id it gave the
    /// connection, which isn't the server's. Asked once per physical connection, before anything reads on it.
    /// </summary>
    public void StopBehindPooler(NpgsqlDataSourceBuilder pool)
    {
        const string Server = "SELECT pg_backend_pid()";
        pool.UsePhysicalConnectionInitializer(
            connection =>
            {
                if (Enabled)
                {
                    using var command = new NpgsqlCommand(Server, connection);
                    _pooler |= (int)command.ExecuteScalar()! != connection.ProcessID;
                }
            },
            async connection =>
            {
                if (Enabled)
                {
                    await using var command = new NpgsqlCommand(Server, connection);
                    _pooler |= (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))! != connection.ProcessID;
                }
            });
    }

    /// <summary>
    /// Whether to prepare <paramref name="sql"/>: when it was also read within the last minute, as long as an idle connection
    /// lives. Preparing costs a round trip per connection, which a page read now and then would pay every time for nothing.
    /// </summary>
    internal bool Keeps(string sql, long now)
    {
        if (!Enabled)
        {
            return false;
        }
        var recently = _lastRead.TryGetValue(sql, out var last) && now - last < PostgresStorageOptions.DefaultIdleLifetimeSeconds * 1000L;
        _lastRead[sql] = now;
        return recently;
    }

    /// <summary>Reads a lookup's rows, on a connection outside a transaction. (<see cref="ReadsTogether"/> does the same for several at once.)</summary>
    public async ValueTask<List<T>> ReadAsync<T>(NpgsqlConnection connection, string sql, Func<NpgsqlDataReader, T> map, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        if (Keeps(sql, Environment.TickCount64))
        {
            try
            {
                return await ReadKeptAsync(connection, sql, map, ct, parameters).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.FeatureNotSupported)
            {
                // "cached plan must not change result type": a migration changed a column the statement returns, here or on another
                // host. Npgsql has dropped the statement and prepares it again next time.
                parameters = [.. parameters.Select(p => p.Clone())];
            }
        }
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await RowsAsync(reader, map, ct).ConfigureAwait(false);
    }

    private async ValueTask<List<T>> ReadKeptAsync<T>(NpgsqlConnection connection, string sql, Func<NpgsqlDataReader, T> map, CancellationToken ct, NpgsqlParameter[] parameters)
    {
        await using var batch = new NpgsqlBatch(connection);
        if (choosesMode)
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand(Generic));
        }
        var lookup = new NpgsqlBatchCommand(sql);
        lookup.Parameters.AddRange(parameters);
        batch.BatchCommands.Add(lookup);
        // Does nothing on a connection that has the statements.
        await batch.PrepareAsync(ct).ConfigureAwait(false);
        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (choosesMode)
        {
            await reader.NextResultAsync(ct).ConfigureAwait(false);
        }
        return await RowsAsync(reader, map, ct).ConfigureAwait(false);
    }

    private static async ValueTask<List<T>> RowsAsync<T>(NpgsqlDataReader reader, Func<NpgsqlDataReader, T> map, CancellationToken ct)
    {
        var rows = new List<T>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(map(reader));
        }
        return rows;
    }
}
