using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Aronia.Jobs;
using Aronia.Postgres;
using Aronia.Storage;
using Aronia.Webhooks;

namespace Aronia.Assistant;

/// <summary>
/// The package's two tables on Postgres (docs/spec/08-agents.md#limits-and-cost), in the host's database and system schema, made by
/// <see cref="AssistantStartup"/> in plain SQL (never by the system migrations): <c>assistant_usage</c>, the tokens each
/// person spent per day (UTC) and model, by kind, and their turns; and <c>assistant_turns</c>, the turn each person has
/// running (<see cref="AssistantTurnLease"/>). No content, prompt or answer is stored.
/// </summary>
public sealed class AssistantUsageStore : IAssistantUsageStore, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;

    /// <summary>The most connections the package's own pool opens, beside the host's budget.</summary>
    public const int MaxConnections = 2;

    public AssistantUsageStore(PostgresStorageOptions storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        var builder = new NpgsqlDataSourceBuilder(storage.ConnectionString);
        builder.ConnectionStringBuilder.SearchPath = storage.Schema;
        builder.ConnectionStringBuilder.MaxPoolSize = MaxConnections;
        storage.CloseIdleConnections(builder.ConnectionStringBuilder);
        _dataSource = builder.Build();
    }

    /// <summary>Makes the tables if they aren't there.</summary>
    public async Task EnsureAsync(CancellationToken ct)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        // Replicas start together, and CREATE TABLE IF NOT EXISTS fails when two make the same table at once.
        await using (var taken = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext('aronia.assistant'))", connection, transaction))
        {
            await taken.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using (var command = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS assistant_usage (
                user_id      text   NOT NULL,
                day          date   NOT NULL,
                model        text   NOT NULL,
                input        bigint NOT NULL DEFAULT 0,
                cache_write  bigint NOT NULL DEFAULT 0,
                cache_read   bigint NOT NULL DEFAULT 0,
                output       bigint NOT NULL DEFAULT 0,
                turns        int    NOT NULL DEFAULT 0,
                PRIMARY KEY (user_id, day, model)
            );
            CREATE TABLE IF NOT EXISTS assistant_turns (
                user_id     text        PRIMARY KEY,
                turn        uuid        NOT NULL,
                expires_at  timestamptz NOT NULL
            )
            """, connection, transaction))
        {
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes the person's running turn for <paramref name="turn"/>, or keeps it for <paramref name="lease"/> longer: false
    /// when another turn holds it. One statement on the row, in the database's time, so every replica agrees.
    /// </summary>
    public async Task<bool> HoldTurnAsync(string userId, Guid turn, TimeSpan lease, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand("""
            INSERT INTO assistant_turns AS t (user_id, turn, expires_at) VALUES ($1, $2, clock_timestamp() + $3)
            ON CONFLICT (user_id) DO UPDATE SET turn = EXCLUDED.turn, expires_at = EXCLUDED.expires_at
                WHERE t.turn = EXCLUDED.turn OR t.expires_at <= clock_timestamp()
            RETURNING true
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = userId });
        command.Parameters.Add(new NpgsqlParameter { Value = turn });
        command.Parameters.Add(new NpgsqlParameter { Value = lease, NpgsqlDbType = NpgsqlDbType.Interval });
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    /// <summary>Ends the person's running turn, if it is still <paramref name="turn"/>.</summary>
    public async Task ReleaseTurnAsync(string userId, Guid turn, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand("DELETE FROM assistant_turns WHERE user_id = $1 AND turn = $2");
        command.Parameters.Add(new NpgsqlParameter { Value = userId });
        command.Parameters.Add(new NpgsqlParameter { Value = turn });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Adds a step's tokens (and a turn, when <paramref name="turn"/>) to the person's day.</summary>
    public async Task RecordAsync(string userId, DateOnly day, string model, AssistantTokens tokens, bool turn, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand("""
            INSERT INTO assistant_usage AS u (user_id, day, model, input, cache_write, cache_read, output, turns)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            ON CONFLICT (user_id, day, model) DO UPDATE SET
                input = u.input + EXCLUDED.input, cache_write = u.cache_write + EXCLUDED.cache_write,
                cache_read = u.cache_read + EXCLUDED.cache_read, output = u.output + EXCLUDED.output, turns = u.turns + EXCLUDED.turns
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = userId });
        command.Parameters.Add(new NpgsqlParameter { Value = day, NpgsqlDbType = NpgsqlDbType.Date });
        command.Parameters.Add(new NpgsqlParameter { Value = model });
        command.Parameters.Add(new NpgsqlParameter { Value = tokens.Input });
        command.Parameters.Add(new NpgsqlParameter { Value = tokens.CacheWrite });
        command.Parameters.Add(new NpgsqlParameter { Value = tokens.CacheRead });
        command.Parameters.Add(new NpgsqlParameter { Value = tokens.Output });
        command.Parameters.Add(new NpgsqlParameter { Value = turn ? 1 : 0 });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The person's tokens on a day, per model.</summary>
    public async Task<IReadOnlyDictionary<string, AssistantTokens>> ReadAsync(string userId, DateOnly day, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand("SELECT model, input, cache_write, cache_read, output FROM assistant_usage WHERE user_id = $1 AND day = $2");
        command.Parameters.Add(new NpgsqlParameter { Value = userId });
        command.Parameters.Add(new NpgsqlParameter { Value = day, NpgsqlDbType = NpgsqlDbType.Date });
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var usage = new Dictionary<string, AssistantTokens>(StringComparer.Ordinal);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            usage[reader.GetString(0)] = new AssistantTokens(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
        }
        return usage;
    }

    /// <summary>Removes all that is kept about a person, whose user was deleted.</summary>
    public async Task DeleteUserAsync(string userId, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand("WITH turns AS (DELETE FROM assistant_turns WHERE user_id = $1) DELETE FROM assistant_usage WHERE user_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = userId });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Removes the days before <paramref name="before"/>; returns how many rows went.</summary>
    public async Task<int> PruneAsync(DateOnly before, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand("DELETE FROM assistant_usage WHERE day < $1");
        command.Parameters.Add(new NpgsqlParameter { Value = before, NpgsqlDbType = NpgsqlDbType.Date });
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
}

/// <summary>The weighted budget per person and day (docs/spec/08-agents.md#limits-and-cost), and the token metric.</summary>
public sealed class AssistantBudget(IAssistantUsageStore store, AssistantOptions options, TimeProvider clock)
{
    public static readonly Meter Meter = new("Aronia.Assistant");

    /// <summary><c>aronia.assistant.tokens</c>, by <c>kind</c>: input, cache_write, cache_read, output.</summary>
    private static readonly Counter<long> Tokens = Meter.CreateCounter<long>("aronia.assistant.tokens", description: "The admin assistant's model tokens, by kind (input, cache_write, cache_read, output)");

    /// <summary>Today, in UTC: the budget's day.</summary>
    public DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    /// <summary>The weighted tokens the person spent today.</summary>
    public async Task<long> UsedAsync(string userId, CancellationToken ct)
    {
        var used = await store.ReadAsync(userId, Today, ct).ConfigureAwait(false);
        return used.Sum(u => options.WeightsFor(u.Key).Weigh(u.Value));
    }

    /// <summary>Whether the person has budget left (always without a budget).</summary>
    public async Task<bool> HasLeftAsync(string userId, CancellationToken ct) =>
        options.DailyBudget is not { } budget || await UsedAsync(userId, ct).ConfigureAwait(false) < budget;

    /// <summary>Records a step's tokens, and counts them in the metric.</summary>
    public async Task RecordAsync(string userId, string model, AssistantTokens tokens, bool turn, CancellationToken ct)
    {
        await store.RecordAsync(userId, Today, model, tokens, turn, ct).ConfigureAwait(false);
        Tokens.Add(tokens.Input, new KeyValuePair<string, object?>("kind", "input"));
        Tokens.Add(tokens.CacheWrite, new KeyValuePair<string, object?>("kind", "cache_write"));
        Tokens.Add(tokens.CacheRead, new KeyValuePair<string, object?>("kind", "cache_read"));
        Tokens.Add(tokens.Output, new KeyValuePair<string, object?>("kind", "output"));
    }
}

/// <summary>
/// <c>assistant.usage.prune</c> (destructive, daily): removes usage rows older than 90 days. Destructive because what it
/// removes can't be restored.
/// </summary>
public sealed class AssistantUsagePruneJob(IAssistantUsageStore store) : IJob
{
    /// <summary>How long usage is kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    public static JobDefinition Definition => new("assistant.usage.prune", "45 3 * * *")
    {
        Destructive = true,
        Description = "Remove the admin assistant's usage counts older than 90 days.",
        Timeout = TimeSpan.FromMinutes(5),
    };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var before = DateOnly.FromDateTime((context.Clock.GetUtcNow() - Retention).UtcDateTime);
        var removed = await store.PruneAsync(before, cancellationToken).ConfigureAwait(false);
        return new JsonObject { ["rows"] = removed };
    }
}

/// <summary>
/// Validates the settings, makes the usage table, and says whether the assistant is on and, if not, why (no model, a
/// restored database, a site-only host). Nothing on a site-only host: the assistant is a CMS surface.
/// </summary>
public sealed partial class AssistantStartup(AssistantState state, IAssistantUsageStore store, ILogger<AssistantStartup> logger) : IAroniaStartupTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        state.Validate();
        await store.EnsureAsync(cancellationToken).ConfigureAwait(false);
        if (await state.OffBecauseAsync(cancellationToken).ConfigureAwait(false) is { } why)
        {
            LogOff(logger, why.Why);
        }
        else
        {
            LogOn(logger, string.Join(", ", state.Options.ModelNames));
        }
    }

    public Task RunSiteOnlyAsync(CancellationToken cancellationToken)
    {
        LogOff(logger, AssistantState.SiteOnly.Why);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The admin assistant is off: {Why}")]
    private static partial void LogOff(ILogger logger, string why);

    [LoggerMessage(Level = LogLevel.Information, Message = "The admin assistant is on, with the models {Models}")]
    private static partial void LogOn(ILogger logger, string models);
}
