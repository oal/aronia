using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>Revoking an OAuth connection finds its tokens, and the tokens they made, by index (the M7 verifier's nit).</summary>
public sealed class RevokeQueryTests
{
    [Fact]
    public async Task Revoking_a_connection_never_scans_the_token_table()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres's query plan (SQLite's: IdentityTests.Credentials_and_a_persons_events_are_found_by_index).");
        await using var host = await Hosts.StartAsync();
        await using var connection = new Npgsql.NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using (var off = new Npgsql.NpgsqlCommand("SET LOCAL search_path = aronia; SET LOCAL enable_seqscan = off", connection, transaction))
        {
            await off.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        await using var explain = new Npgsql.NpgsqlCommand("EXPLAIN " + Aronia.Postgres.PostgresIdentityStore.RevokeAuthorizationTokensSql, connection, transaction);
        explain.Parameters.Add(new Npgsql.NpgsqlParameter { Value = Guid.NewGuid(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        explain.Parameters.Add(new Npgsql.NpgsqlParameter { Value = DateTimeOffset.UtcNow, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
        var plan = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                plan.Add(reader.GetString(0));
            }
        }
        var text = string.Join('\n', plan);
        Assert.Contains("api_tokens_authorization", text, StringComparison.Ordinal);
        Assert.Contains("api_tokens_parent", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Seq Scan", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("user")]
    [InlineData("delete-user")]
    [InlineData("session")]
    [InlineData("client")]
    [InlineData("token")]
    public async Task Revoking_or_deleting_tokens_finds_them_by_index_whatever_the_root(string root)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres's query plan (SQLite's: IdentityTests.Credentials_and_a_persons_events_are_found_by_index).");
        await using var host = await Hosts.StartAsync();
        await using var connection = new Npgsql.NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using (var off = new Npgsql.NpgsqlCommand("SET LOCAL search_path = aronia; SET LOCAL enable_seqscan = off", connection, transaction))
        {
            await off.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        var (sql, indexes) = root switch
        {
            "user" => (Aronia.Postgres.PostgresIdentityStore.RevokeUserTokensSql,
                new[] { "api_tokens_user", "api_tokens_authorization", "api_tokens_creator", "api_tokens_parent" }),
            "delete-user" => (Aronia.Postgres.PostgresIdentityStore.DeleteUserTokensSql,
                new[] { "api_tokens_user", "api_tokens_authorization", "api_tokens_creator", "api_tokens_parent" }),
            "session" => (Aronia.Postgres.PostgresIdentityStore.EndSessionTokensSql,
                new[] { "api_tokens_session", "api_tokens_parent", "api_tokens_creator" }),
            "client" => (Aronia.Postgres.PostgresIdentityStore.RevokeClientTokensSql,
                new[] { "api_tokens_client", "api_tokens_parent", "api_tokens_creator" }),
            _ => (Aronia.Postgres.PostgresOperationStore.RevokeTokenSql, new[] { "api_tokens_parent", "api_tokens_creator" }),
        };
        await using var explain = new Npgsql.NpgsqlCommand("EXPLAIN " + sql, connection, transaction);
        if (root == "token")
        {
            explain.Parameters.Add(new Npgsql.NpgsqlParameter { Value = Guid.NewGuid(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        }
        else
        {
            explain.Parameters.Add(new Npgsql.NpgsqlParameter { Value = root == "client" ? "svc_test" : "kari@example.com", NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        }
        if (root != "delete-user")
        {
            explain.Parameters.Add(new Npgsql.NpgsqlParameter { Value = DateTimeOffset.UtcNow, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
        }
        var plan = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                plan.Add(reader.GetString(0));
            }
        }
        var text = string.Join('\n', plan);
        Assert.All(indexes, index => Assert.Contains(index, text, StringComparison.Ordinal));
        Assert.DoesNotContain("Seq Scan", text, StringComparison.Ordinal);
    }
}
