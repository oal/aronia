using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Npgsql;
using NpgsqlTypes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Hosting;
using Aronia.Sqlite;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.TestStorage;

/// <summary>
/// A connection to a test host's database, for what a test reads or changes behind the host's back. Tests write Postgres
/// SQL. On SQLite it is rewritten where the two differ in spelling only; a statement that differs in more is given in
/// both (<see cref="Of"/>).
/// </summary>
public sealed partial class TestDb : IAsyncDisposable
{
    private readonly DbConnection _connection;

    private DbTransaction? _transaction;

    private TestDb(DbConnection connection) => _connection = connection;

    public bool IsSqlite => _connection is SqliteConnection;

    public static Task<TestDb> OpenAsync(AroniaTestHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return OpenAsync(host.ConnectionString);
    }

    public static async Task<TestDb> OpenAsync(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        if (connectionString.StartsWith("Data Source=", StringComparison.Ordinal))
        {
            var sqlite = new SqliteConnection(connectionString);
            await sqlite.OpenAsync().ConfigureAwait(false);
            SqliteDb.Register(sqlite);
            sqlite.CreateFunction("md5", (string? text) => text is null ? null : Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text))), isDeterministic: true);
            sqlite.CreateFunction("canonical", (string? json) => json is null ? null : Sorted(JsonNode.Parse(json))?.ToJsonString() ?? "null", isDeterministic: true);
            sqlite.CreateFunction("repeat", (string text, int times) => string.Concat(Enumerable.Repeat(text, times)), isDeterministic: true);
            sqlite.CreateFunction("jsonb_without", (string? json, string key) =>
            {
                var from = json is null ? null : JsonNode.Parse(json)!.AsObject();
                from?.Remove(key);
                return from?.ToJsonString();
            }, isDeterministic: true);
            sqlite.CreateFunction("to_tsvector", (string config, string text) =>
                SearchText.Vector(new JsonObject { ["sys"] = new JsonObject { ["title"] = text } }, [], config), isDeterministic: true);
            sqlite.CreateFunction("sha256", (string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text)), isDeterministic: true);
            sqlite.CreateFunction("to_jsonb", (string? text) => text is null ? null : JsonValue.Create(text).ToJsonString(), isDeterministic: true);
            sqlite.CreateFunction("jsonb_concat", (string? a, string? b) => a is null || b is null ? null
                : new JsonObject(JsonNode.Parse(a)!.AsObject().Where(p => !JsonNode.Parse(b)!.AsObject().ContainsKey(p.Key)).Concat(JsonNode.Parse(b)!.AsObject())
                    .Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))).ToJsonString(), isDeterministic: true);
            sqlite.CreateFunction("jsonb_set", (string? json, string path, string? value) => value is null ? null : WithPath(json, path, JsonNode.Parse(value), remove: false), isDeterministic: true);
            sqlite.CreateFunction("jsonb_delete_path", (string? json, string path) => WithPath(json, path, null, remove: true), isDeterministic: true);
            return new TestDb(sqlite);
        }
        var postgres = new NpgsqlConnection(connectionString);
        await postgres.OpenAsync().ConfigureAwait(false);
        return new TestDb(postgres);
    }

    /// <summary>The statement for this database: SQLite's is run as written.</summary>
    public string Of(string postgres, string sqlite) => IsSqlite ? Verbatim + sqlite : postgres;

    /// <summary><see cref="Of"/> before a connection is open: the statement for the storage this run was started with.</summary>
    public static string Either(string postgres, string sqlite) => SqliteTestStorage.Selected ? Verbatim + sqlite : postgres;

    /// <summary>What the run's database throws for a failure that goes away when tried again.</summary>
    public static Exception TransientFailure() => SqliteTestStorage.Selected
        ? new SqliteException("database is locked", 5) : new PostgresException("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected);

    /// <summary>What the run's database throws when it refuses the data.</summary>
    public static Exception RefusedData() => SqliteTestStorage.Selected
        ? new SqliteException("datatype mismatch", 20) : new PostgresException("value too long", "ERROR", "ERROR", PostgresErrorCodes.StringDataRightTruncation);

    /// <summary>What the run's database throws when it can't be reached.</summary>
    public static Exception OutOfReach() => SqliteTestStorage.Selected
        ? new SqliteException("unable to open database file", 14)
        : new NpgsqlException("Failed to connect", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));

    /// <summary>Configures an app of a test's own on a test host's database.</summary>
    public static AroniaBuilder Use(AroniaBuilder cms, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        return SqliteTestStorage.Selected ? cms.UseSqlite(new SqliteConnectionStringBuilder(connectionString).DataSource) : Postgres.AroniaBuilderExtensions.UsePostgres(cms, connectionString);
    }

    /// <summary>The run's storage itself, for a test that wraps it.</summary>
    public static IStorage StorageOf(IServiceProvider services) => SqliteTestStorage.Selected
        ? services.GetRequiredService<SqliteStorage>() : services.GetRequiredService<Postgres.PostgresStorage>();

    /// <summary>Whether something in the host waits for a lock it names itself (an advisory lock on Postgres, a claim on SQLite).</summary>
    public static async Task<bool> WaitsForLockAsync(AroniaTestHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (SqliteTestStorage.Selected)
        {
            return host.Services.GetRequiredService<SqliteStorage>().Connections.Waiting > 0;
        }
        await using var db = await OpenAsync(host).ConfigureAwait(false);
        return await db.NumberAsync("SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())").ConfigureAwait(false) > 0;
    }

    /// <summary>Whether something in the host keeps a transaction open without running a statement (on SQLite: has the right to write).</summary>
    public static async Task<bool> HoldsTransactionAsync(AroniaTestHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (SqliteTestStorage.Selected)
        {
            return host.Services.GetRequiredService<SqliteStorage>().Connections.Writer.CurrentCount == 0;
        }
        await using var db = await OpenAsync(host).ConfigureAwait(false);
        return await db.NumberAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND state LIKE 'idle in transaction%'").ConfigureAwait(false) > 0;
    }

    /// <summary>How many of a table's rows have the text in any column.</summary>
    public async Task<long> RowsNamingAsync(string table, string text)
    {
        if (!IsSqlite)
        {
            return await NumberAsync($"SELECT count(*) FROM aronia.{table} t WHERE t::text LIKE '%' || $1 || '%'", text).ConfigureAwait(false);
        }
        var anywhere = await ScalarAsync(Verbatim + "SELECT group_concat('instr(CAST(' || name || ' AS TEXT), $1) > 0', ' OR ') FROM pragma_table_info($1)", table).ConfigureAwait(false);
        return await NumberAsync($"{Verbatim}SELECT count(*) FROM {table} WHERE {anywhere}", text).ConfigureAwait(false);
    }

    /// <summary>A column of texts: an array in Postgres, a JSON array in SQLite.</summary>
    public static string[] Texts(DbDataReader reader, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return reader is SqliteDataReader ? [.. JsonNode.Parse(reader.GetString(ordinal))!.AsArray().Select(t => (string)t!)] : reader.GetFieldValue<string[]>(ordinal);
    }

    private const string Verbatim = "/* sqlite */ ";

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Tests' own SQL.")]
    public DbCommand Command(string sql, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(args);
        var command = _connection.CreateCommand();
        command.Transaction = _transaction is { Connection: not null } ? _transaction : null;
        command.CommandText = IsSqlite && !sql.StartsWith(Verbatim, StringComparison.Ordinal) ? Translate(sql) : sql;
        foreach (var arg in args)
        {
            command.Bind(arg);
        }
        return command;
    }

    public async Task<object?> ScalarAsync(string sql, params object?[] args)
    {
        await using var command = Command(sql, args);
        return await command.ExecuteScalarAsync().ConfigureAwait(false) is { } value and not DBNull ? value : null;
    }

    public async Task<long> NumberAsync(string sql, params object?[] args) => Convert.ToInt64(await ScalarAsync(sql, args).ConfigureAwait(false), CultureInfo.InvariantCulture);

    public async Task<bool> TrueAsync(string sql, params object?[] args) => Convert.ToBoolean(await ScalarAsync(sql, args).ConfigureAwait(false), CultureInfo.InvariantCulture);

    public async Task<Guid?> IdAsync(string sql, params object?[] args) => await ScalarAsync(sql, args).ConfigureAwait(false) switch
    {
        null => null,
        Guid id => id,
        var text => Guid.Parse((string)text),
    };

    public async Task<int> ExecuteAsync(string sql, params object?[] args)
    {
        await using var command = Command(sql, args);
        return await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>A transaction the commands made while it is open take part in.</summary>
    public async Task<DbTransaction> BeginAsync() => _transaction = await _connection.BeginTransactionAsync().ConfigureAwait(false);

    /// <summary>One that only reads: on SQLite it isn't the writer.</summary>
    public async Task<DbTransaction> BeginReadAsync() =>
        _transaction = _connection is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: true) : await _connection.BeginTransactionAsync().ConfigureAwait(false);

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    /// <summary>Postgres's <c>jsonb_set</c> and <c>#-</c>: a path (<c>{a,0,b}</c>) that leads nowhere changes nothing.</summary>
    private static string? WithPath(string? json, string path, JsonNode? value, bool remove)
    {
        if (json is null)
        {
            return null;
        }
        var root = JsonNode.Parse(json);
        var steps = path.Trim('{', '}').Split(',');
        var at = root;
        foreach (var step in steps[..^1])
        {
            at = at switch { JsonObject o => o[step], JsonArray a when int.Parse(step, CultureInfo.InvariantCulture) is var i && i < a.Count => a[i], _ => null };
        }
        switch (at)
        {
            case JsonObject o when remove:
                o.Remove(steps[^1]);
                break;
            case JsonObject o:
                o[steps[^1]] = value;
                break;
            case JsonArray a when int.Parse(steps[^1], CultureInfo.InvariantCulture) is var i && i < a.Count:
                if (remove)
                {
                    a.RemoveAt(i);
                }
                else
                {
                    a[i] = value;
                }
                break;
        }
        return root?.ToJsonString();
    }

    private static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Sorted)]),
        _ => node?.DeepClone(),
    };

    /// <summary>Postgres SQL as SQLite spells it. What it doesn't know fails as SQLite's syntax error.</summary>
    private static string Translate(string sql)
    {
        sql = sql.Replace("SET search_path = aronia, public; ", "", StringComparison.Ordinal).Replace("SET search_path = aronia; ", "", StringComparison.Ordinal);
        sql = Schema().Replace(sql, "");
        sql = Cast().Replace(sql, "");
        sql = sql.Replace("clock_timestamp()", "now()", StringComparison.Ordinal);
        sql = Any().Replace(sql, "IN (SELECT value FROM json_each($1))");
        sql = Shifted().Replace(sql, "strftime('%Y-%m-%dT%H:%M:%f000Z', $1, '$2$3')").Replace("strftime('%Y-%m-%dT%H:%M:%f000Z', now(), ", "strftime('%Y-%m-%dT%H:%M:%f000Z', 'now', ", StringComparison.Ordinal);
        sql = Now().Replace(sql, "strftime('%Y-%m-%dT%H:%M:%f000Z', 'now')");
        sql = Without().Replace(sql, "jsonb_without($1, $2)");
        sql = Merge().Replace(sql, "jsonb_concat($1, $2)");
        sql = Target().Replace(sql, "UPDATE $1 AS $2 SET");
        sql = sql.Replace("sha256(convert_to($1, 'UTF8'))", "sha256($1)", StringComparison.Ordinal).Replace("cardinality(", "json_array_length(", StringComparison.Ordinal)
            .Replace("FROM pg_indexes", "FROM (SELECT 'aronia' AS schemaname, name AS indexname, sql AS indexdef FROM sqlite_master WHERE type = 'index')", StringComparison.Ordinal);
        sql = sql.Replace("changed_fields = '{}'", "changed_fields = '[]'", StringComparison.Ordinal);
        sql = sql.Replace("decode($1, 'hex')", "unhex($1)", StringComparison.Ordinal).Replace("strpos(", "instr(", StringComparison.Ordinal);
        sql = Bytes().Replace(sql, "x'$1'");
        sql = Scope().Replace(sql, "'[\"$1\"]'");
        sql = ArrayOf().Replace(sql, "json_array($1)");
        sql = Contains().Replace(sql, "NOT EXISTS (SELECT value FROM json_each($2) EXCEPT SELECT value FROM json_each($1))");
        sql = Column().Replace(sql, "pragma_table_info('$1') WHERE name = '$2'");
        sql = HasKey().Replace(sql, "($1 -> $2) IS NOT NULL");
        sql = WithoutPath().Replace(sql, "jsonb_delete_path($1, $2)");
        sql = sql.Replace("jsonb_build_object(", "json_object(", StringComparison.Ordinal).Replace("jsonb_array_length(", "json_array_length(", StringComparison.Ordinal)
            .Replace("gen_random_uuid()", "uuidv7()", StringComparison.Ordinal);
        return sql;
    }

    [GeneratedRegex(@"\baronia\.(?=""?[a-z_]+)")]
    private static partial Regex Schema();

    [GeneratedRegex(@"::(uuid|text|jsonb|json|int|integer|bigint|boolean|timestamptz)(\[\])?")]
    private static partial Regex Cast();

    [GeneratedRegex(@"= ANY ?\(([^()]+)\)")]
    private static partial Regex Any();

    [GeneratedRegex(@"\bARRAY\[((?:'[^']*'(?:, )?)+)\]")]
    private static partial Regex ArrayOf();

    [GeneratedRegex(@"'\\x([0-9a-f]+)'")]
    private static partial Regex Bytes();

    [GeneratedRegex(@"'\{(\w+:\w+)\}'")]
    private static partial Regex Scope();

    [GeneratedRegex(@"\b(\w+) @> (json_array\([^()]*\))")]
    private static partial Regex Contains();

    [GeneratedRegex(@"information_schema\.columns WHERE table_schema = 'aronia' AND table_name = '(\w+)' AND column_name = '(\w+)'")]
    private static partial Regex Column();

    [GeneratedRegex(@"\bnow\(\)")]
    private static partial Regex Now();

    [GeneratedRegex(@"(\w+(?:\(\))?) ([-+]) interval '(\d+ \w+)'")]
    private static partial Regex Shifted();

    [GeneratedRegex(@"((?:\b\w\.)?\bdata|\bdoc|\(doc -> 'fields'\)) - ('\w+'|\$\d+)")]
    private static partial Regex Without();

    [GeneratedRegex(@"\bUPDATE (\w+) (?!SET\b|AS\b)(\w+) SET\b")]
    private static partial Regex Target();

    [GeneratedRegex(@"(\b(?:data|doc|payload)|\(jsonb_without\((?:[^()]|\([^()]*\))*\)\)) \|\| ('\{[^']*\}'|\$\d+|jsonb_build_object\([^()]*\))")]
    private static partial Regex Merge();

    [GeneratedRegex(@"\b([a-z_.]+(?: -> '\w+')*) \? ('[^']+'|\$\d+)")]
    private static partial Regex HasKey();

    [GeneratedRegex(@"\b([a-z_.]+) #- ('\{[^']+\}')")]
    private static partial Regex WithoutPath();
}

public static class TestCommands
{
    /// <summary>Adds the next positional parameter (<c>$1</c> first). A null is an id's: Postgres needs a type for it.</summary>
    public static void Bind(this DbCommand command, object? value)
    {
        ArgumentNullException.ThrowIfNull(command);
        command.Parameters.Add(command is NpgsqlCommand
            ? value is null ? new NpgsqlParameter { Value = DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid } : new NpgsqlParameter { Value = value }
            : new SqliteParameter("$" + (command.Parameters.Count + 1).ToString(CultureInfo.InvariantCulture), Stored(value)));
    }

    private static object Stored(object? value) => value switch
    {
        null => DBNull.Value,
        Guid id => Sql.Id(id),
        DateTimeOffset time => Sql.TimeText(time),
        DateTime time => Sql.TimeText(new DateTimeOffset(time)),
        bool flag => flag ? 1L : 0L,
        IEnumerable<Guid> ids => new JsonArray([.. ids.Select(i => (JsonNode)Sql.Id(i))]).ToJsonString(),
        IEnumerable<string> texts => new JsonArray([.. texts.Select(t => (JsonNode)t)]).ToJsonString(),
        _ => value,
    };
}
