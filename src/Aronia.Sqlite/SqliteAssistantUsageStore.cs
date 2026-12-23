using System.Globalization;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>
/// The admin assistant's two tables in the site's file, made when the assistant is added. The turn's lease runs on the
/// process's clock, which is the database's here.
/// </summary>
internal sealed class SqliteAssistantUsageStore(SqliteConnections connections) : IAssistantUsageStore
{
    public Task EnsureAsync(CancellationToken ct) => connections.WriteAsync(db =>
    {
        db.Run("""
            CREATE TABLE IF NOT EXISTS assistant_usage (
                user_id TEXT NOT NULL,
                day TEXT NOT NULL,
                model TEXT NOT NULL,
                input INTEGER NOT NULL DEFAULT 0,
                cache_write INTEGER NOT NULL DEFAULT 0,
                cache_read INTEGER NOT NULL DEFAULT 0,
                output INTEGER NOT NULL DEFAULT 0,
                turns INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (user_id, day, model)
            ) STRICT
            """);
        db.Run("CREATE TABLE IF NOT EXISTS assistant_turns (user_id TEXT NOT NULL PRIMARY KEY, turn TEXT NOT NULL, expires_at TEXT NOT NULL) STRICT");
        return 0;
    }, ct).AsTask();

    public async Task<bool> HoldTurnAsync(string userId, Guid turn, TimeSpan lease, CancellationToken ct) =>
        await connections.WriteAsync(db =>
        {
            // Read once this is the writer: it may have waited.
            var now = DateTimeOffset.UtcNow;
            return db.Execute("""
                INSERT INTO assistant_turns AS t (user_id, turn, expires_at) VALUES ($1, $2, $3)
                ON CONFLICT (user_id) DO UPDATE SET turn = excluded.turn, expires_at = excluded.expires_at
                    WHERE t.turn = excluded.turn OR t.expires_at <= $4
                """, Sql.Text(userId), Sql.Uuid(turn), Sql.Time(now + lease), Sql.Time(now));
        }, ct).ConfigureAwait(false) == 1;

    public async Task ReleaseTurnAsync(string userId, Guid turn, CancellationToken ct) =>
        await connections.WriteAsync(db => db.Execute("DELETE FROM assistant_turns WHERE user_id = $1 AND turn = $2", Sql.Text(userId), Sql.Uuid(turn)), ct).ConfigureAwait(false);

    public async Task RecordAsync(string userId, DateOnly day, string model, AssistantTokens tokens, bool turn, CancellationToken ct) =>
        await connections.WriteAsync(db => db.Execute("""
            INSERT INTO assistant_usage AS u (user_id, day, model, input, cache_write, cache_read, output, turns)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            ON CONFLICT (user_id, day, model) DO UPDATE SET
                input = u.input + excluded.input, cache_write = u.cache_write + excluded.cache_write,
                cache_read = u.cache_read + excluded.cache_read, output = u.output + excluded.output, turns = u.turns + excluded.turns
            """, Sql.Text(userId), Day(day), Sql.Text(model), Sql.Long(tokens.Input), Sql.Long(tokens.CacheWrite), Sql.Long(tokens.CacheRead), Sql.Long(tokens.Output),
            Sql.Int(turn ? 1 : 0)), ct).ConfigureAwait(false);

    public async Task<IReadOnlyDictionary<string, AssistantTokens>> ReadAsync(string userId, DateOnly day, CancellationToken ct)
    {
        var db = await connections.RentAsync(ct).ConfigureAwait(false);
        try
        {
            return db.List("SELECT model, input, cache_write, cache_read, output FROM assistant_usage WHERE user_id = $1 AND day = $2",
                r => (r.GetString(0), new AssistantTokens(r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4))), Sql.Text(userId), Day(day))
                .ToDictionary(StringComparer.Ordinal);
        }
        finally
        {
            connections.Return(db);
        }
    }

    public async Task DeleteUserAsync(string userId, CancellationToken ct) =>
        await connections.WriteAsync(db => db.Execute("DELETE FROM assistant_turns WHERE user_id = $1", Sql.Text(userId))
            + db.Execute("DELETE FROM assistant_usage WHERE user_id = $1", Sql.Text(userId)), ct).ConfigureAwait(false);

    public async Task<int> PruneAsync(DateOnly before, CancellationToken ct) =>
        await connections.WriteAsync(db => db.Execute("DELETE FROM assistant_usage WHERE day < $1", Day(before)), ct).ConfigureAwait(false);

    private static Microsoft.Data.Sqlite.SqliteParameter Day(DateOnly day) => Sql.Text(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
}
