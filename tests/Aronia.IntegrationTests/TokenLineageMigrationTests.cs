using Aronia.TestStorage;
using Aronia.Testing;
using Npgsql;

namespace Aronia.IntegrationTests;

/// <summary>
/// System migrations that revoke legacy credentials (Postgres' 0015; SQLite's 0004 is tested in <c>MigrationTests</c>):
/// a token whose creator user was already disabled or deleted before every token recorded its parent is revoked with
/// its descendants, and approvals given with a revoked token are voided for good.
/// </summary>
public sealed class TokenLineageMigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migration_0015_revokes_legacy_tokens_of_disabled_and_deleted_users_and_voids_their_approvals()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' migration; SQLite's counterpart is in Aronia.Sqlite.Tests (MigrationTests).");
        await using var host = await Hosts.StartAsync();
        var schema = "token_migration_" + Guid.NewGuid().ToString("N")[..8];
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        async Task<int> ExecuteAsync(string sql, params (string Name, NpgsqlTypes.NpgsqlDbType Type, object Value)[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, type, value) in parameters)
            {
                command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value });
            }
            return await command.ExecuteNonQueryAsync(Ct);
        }
        await ExecuteAsync($$"""CREATE SCHEMA "{{schema}}" """);
        try
        {
            var target = Aronia.Postgres.Migrator.Migrations.Single(m => m.Name == "0015_token_creators");
            foreach (var migration in Aronia.Postgres.Migrator.Migrations.Where(m => m.Version < target.Version))
            {
                await ExecuteAsync($$"""SET search_path TO "{{schema}}"; {{migration.Sql}}""");
            }

            var disabled = Guid.Parse("01990000-0000-7000-8000-000000000001");
            var disabledChild = Guid.Parse("01990000-0000-7000-8000-000000000002");
            var deleted = Guid.Parse("01990000-0000-7000-8000-000000000003");
            var active = Guid.Parse("01990000-0000-7000-8000-000000000004");
            var rejoined = Guid.Parse("01990000-0000-7000-8000-000000000005");
            var eventId = Guid.Parse("01990000-0000-7000-8000-000000000012");
            var changeset = Guid.Parse("01990000-0000-7000-8000-000000000010");
            var review = Guid.Parse("01990000-0000-7000-8000-000000000011");
            await ExecuteAsync($$"""
                SET search_path TO "{{schema}}";
                INSERT INTO users (id, email, name, created_at, disabled_at)
                    VALUES ('disabled@example.com', 'disabled@example.com', 'Disabled', '2027-01-01T00:00:00Z', '2027-01-02T00:00:00Z');
                INSERT INTO users (id, email, name, created_at)
                    VALUES ('active@example.com', 'active@example.com', 'Active', '2027-01-01T00:00:00Z'),
                           ('rejoined@example.com', 'rejoined@example.com', 'Rejoined', '2027-01-01T00:00:00Z');
                INSERT INTO events (id, type, retention, actor, payload, at)
                    VALUES (@eventId, 'user.disabled', 'audit', '{"kind":"system","id":"system"}', '{"user":"rejoined@example.com"}', '2027-01-02T00:00:00Z');
                INSERT INTO api_tokens (id, kind, token_hash, display, name, details, created_at, created_by) VALUES
                    (@disabled, 'service', decode('01', 'hex'), 'ars_disabled', 'disabled service', '{}', '2027-01-03T00:00:00Z',
                        '{"kind":"user","id":"disabled@example.com"}'),
                    (@child, 'read', decode('02', 'hex'), 'arr_disabled_child', 'disabled child', '{}', '2027-01-03T00:00:00Z',
                        ('{"kind":"service","id":"service:' || @disabled::text || '"}')::jsonb),
                    (@deleted, 'service', decode('03', 'hex'), 'ars_deleted', 'deleted service', '{}', '2027-01-03T00:00:00Z',
                        '{"kind":"user","id":"deleted-user:0123456789abcdef"}'),
                    (@active, 'service', decode('04', 'hex'), 'ars_active', 'active service', '{}', '2027-01-03T00:00:00Z',
                        '{"kind":"user","id":"active@example.com"}'),
                    (@rejoined, 'service', decode('05', 'hex'), 'ars_rejoined', 'rejoined service', '{}', '2027-01-03T00:00:00Z',
                        '{"kind":"user","id":"rejoined@example.com"}');
                INSERT INTO changesets (id, title, kind, owner, state, content_hash, created_at, updated_at)
                    VALUES (@changeset, 'Approved', 'named', '{}', 'approved', 'sha256:x', '2027-01-03T00:00:00Z', '2027-01-03T00:00:00Z');
                INSERT INTO changeset_reviews (id, changeset_id, kind, content_hash, actor, method, at)
                    VALUES (@review, @changeset, 'approved', 'sha256:x',
                        ('{"kind":"user","id":"disabled@example.com","tokenId":"' || @disabled::text || '"}')::jsonb, 'passkey', '2027-01-03T00:00:00Z');
                """, ("disabled", NpgsqlTypes.NpgsqlDbType.Uuid, disabled),
                ("child", NpgsqlTypes.NpgsqlDbType.Uuid, disabledChild), ("deleted", NpgsqlTypes.NpgsqlDbType.Uuid, deleted),
                ("active", NpgsqlTypes.NpgsqlDbType.Uuid, active), ("rejoined", NpgsqlTypes.NpgsqlDbType.Uuid, rejoined),
                ("eventId", NpgsqlTypes.NpgsqlDbType.Uuid, eventId), ("changeset", NpgsqlTypes.NpgsqlDbType.Uuid, changeset),
                ("review", NpgsqlTypes.NpgsqlDbType.Uuid, review));
            await ExecuteAsync($$"""SET search_path TO "{{schema}}"; {{target.Sql}}""");

            await using var query = new NpgsqlCommand($$"""
                SELECT string_agg(name || '=' || (revoked_at IS NOT NULL)::text, ';' ORDER BY name) FROM "{{schema}}".api_tokens
                """, connection);
            Assert.Equal("active service=false;deleted service=true;disabled child=true;disabled service=true;rejoined service=true",
                (string?)await query.ExecuteScalarAsync(Ct));
            await using var voided = new NpgsqlCommand($$"""
                SELECT count(*) FROM "{{schema}}".changeset_reviews WHERE voided_at IS NOT NULL
                """, connection);
            Assert.Equal(1L, (long)(await voided.ExecuteScalarAsync(Ct))!);
        }
        finally
        {
            await ExecuteAsync($$"""DROP SCHEMA IF EXISTS "{{schema}}" CASCADE""");
        }
    }
}
