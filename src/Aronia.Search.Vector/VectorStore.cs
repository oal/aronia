using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using Aronia.Postgres;

namespace Aronia.Search.Vector;

/// <summary>What the vector index holds and for which model, as startup found it.</summary>
public sealed class VectorState
{
    /// <summary>Whether startup made (or found) the index for the configured model and dimensions.</summary>
    public bool Ready { get; internal set; }

    /// <summary>The schema the <c>vector</c> extension is installed in.</summary>
    public string ExtensionSchema { get; internal set; } = "public";
}

/// <summary>A published document as the indexer reads it.</summary>
public sealed record PublishedText(string? SiteId, Guid EntryId, string Locale, string Type, string Visibility, string Document);

/// <summary>One chunk to store: its document's key, its position, its text's hash and its embedding.</summary>
public sealed record VectorChunk(string? SiteId, Guid EntryId, string Locale, int Chunk, string Type, string Visibility, byte[] TextHash, float[] Embedding);

/// <summary>
/// The package's storage (docs/spec/10-platform.md#search), in the host's database and system schema: the <c>vector</c>
/// extension (created here, only when the package is used; never by the system migrations), <c>vector_meta</c> (the model
/// and dimensions the index was built for, when a full build finished, and which fields' text it holds) and <c>vector_chunks</c> (one row per chunk of
/// each published document: its embedding, with an HNSW index for cosine distance). A different model or dimensions
/// drop and recreate the chunks, which the indexer then builds again.
/// </summary>
public sealed class VectorStore : IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;

    public VectorStore(PostgresStorageOptions storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        var builder = new NpgsqlDataSourceBuilder(storage.ConnectionString);
        builder.ConnectionStringBuilder.SearchPath = storage.Schema;
        // Outside the host's connection budget (02): startup and the indexer use one connection at a time.
        builder.ConnectionStringBuilder.MaxPoolSize = MaxConnections;
        storage.CloseIdleConnections(builder.ConnectionStringBuilder);
        _dataSource = builder.Build();
        Schema = storage.Schema;
    }

    public string Schema { get; }

    /// <summary>The most connections the package's own pool opens, beside the host's budget.</summary>
    public const int MaxConnections = 2;

    /// <summary>
    /// Makes the extension and the tables if they aren't there, and the chunks table again when the model or the dimensions
    /// changed (an advisory lock keeps replicas starting together from doing it twice). Returns the extension's schema and
    /// whether the chunks were (re)made.
    /// </summary>
    public async Task<(string ExtensionSchema, bool Rebuilt)> EnsureAsync(string model, int dimensions, CancellationToken ct)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock(hashtext('aronia.search.vector'))", ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, $"CREATE EXTENSION IF NOT EXISTS vector SCHEMA {Ident(Schema)}", ct).ConfigureAwait(false);
        string ns;
        await using (var find = new NpgsqlCommand("SELECT n.nspname FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'vector'", connection, transaction))
        {
            ns = (string)(await find.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }
        await ExecuteAsync(connection, transaction, """
            CREATE TABLE IF NOT EXISTS vector_meta (
                id           int PRIMARY KEY CHECK (id = 1),
                model        text NOT NULL,
                dimensions   int NOT NULL,
                text_version text NOT NULL DEFAULT '',
                built_at     timestamptz NULL,
                fields       text NULL
            );
            ALTER TABLE vector_meta ADD COLUMN IF NOT EXISTS text_version text NOT NULL DEFAULT '', ADD COLUMN IF NOT EXISTS fields text NULL
            """, ct).ConfigureAwait(false);
        string? storedModel = null;
        int? storedDimensions = null;
        string? storedTextVersion = null;
        await using (var read = new NpgsqlCommand("SELECT model, dimensions, text_version FROM vector_meta WHERE id = 1", connection, transaction))
        await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                (storedModel, storedDimensions, storedTextVersion) = (reader.GetString(0), reader.GetInt32(1), reader.GetString(2));
            }
        }
        bool exists;
        await using (var check = new NpgsqlCommand("SELECT to_regclass('vector_chunks') IS NOT NULL", connection, transaction))
        {
            exists = (bool)(await check.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }
        var rebuilt = !exists || storedModel != model || storedDimensions != dimensions || storedTextVersion != DocumentText.Version;
        if (rebuilt)
        {
            var vector = $"{Ident(ns)}.vector({dimensions.ToString(CultureInfo.InvariantCulture)})";
            await ExecuteAsync(connection, transaction, $"""
                DROP TABLE IF EXISTS vector_chunks;
                CREATE TABLE vector_chunks (
                    site_id     text NULL,
                    entry_id    uuid NOT NULL,
                    locale      text NOT NULL,
                    chunk       int NOT NULL,
                    type        text NOT NULL,
                    visibility  text NOT NULL,
                    text_hash   bytea NOT NULL,
                    embedding   {vector} NOT NULL
                );
                CREATE UNIQUE INDEX vector_chunks_key ON vector_chunks (entry_id, locale, coalesce(site_id, ''), chunk);
                CREATE INDEX vector_chunks_hash ON vector_chunks (text_hash);
                CREATE INDEX vector_chunks_embedding ON vector_chunks USING hnsw (embedding {Ident(ns)}.vector_cosine_ops);
                INSERT INTO vector_meta (id, model, dimensions, text_version, built_at) VALUES (1, @model, @dimensions, @text_version, NULL)
                ON CONFLICT (id) DO UPDATE SET model = EXCLUDED.model, dimensions = EXCLUDED.dimensions, text_version = EXCLUDED.text_version, built_at = NULL, fields = NULL
                """, ct, ("model", model), ("dimensions", dimensions), ("text_version", DocumentText.Version)).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return (ns, rebuilt);
    }

    /// <summary>The extension's schema when the tables are there for the model, made by another host; null otherwise. Makes nothing.</summary>
    public async Task<string?> FindAsync(string model, int dimensions, CancellationToken ct)
    {
        await using (var exists = _dataSource.CreateCommand("SELECT to_regclass('vector_meta') IS NOT NULL AND to_regclass('vector_chunks') IS NOT NULL"))
        {
            if (await exists.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
            {
                return null;
            }
        }
        await using var command = _dataSource.CreateCommand(
            "SELECT (SELECT n.nspname FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'vector') FROM vector_meta WHERE id = 1 AND model = $1 AND dimensions = $2 AND text_version = $3");
        command.Parameters.Add(new NpgsqlParameter { Value = model });
        command.Parameters.Add(new NpgsqlParameter { Value = dimensions });
        command.Parameters.Add(new NpgsqlParameter { Value = DocumentText.Version });
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    /// <summary>Whether a full build finished for the current model.</summary>
    public async Task<bool> IsBuiltAsync(CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand("SELECT built_at IS NOT NULL FROM vector_meta WHERE id = 1");
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    /// <summary>The fields whose text the index holds (<see cref="EmbeddedFields"/>); null for one from before it remembered them.</summary>
    internal async Task<string?> FieldsAsync(CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand("SELECT fields FROM vector_meta WHERE id = 1");
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    /// <summary>
    /// Remembers the fields the index holds the text of from now on, and removes the chunks of <paramref name="outdated"/> types with it. With
    /// <paramref name="rebuild"/> the index counts as not built until everything has been indexed again.
    /// </summary>
    internal async Task SetFieldsAsync(string fields, IReadOnlyList<string> outdated, bool rebuild, CancellationToken ct)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "DELETE FROM vector_chunks WHERE type = ANY(@types)", ct, ("types", outdated.ToArray())).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "UPDATE vector_meta SET fields = @fields, built_at = CASE WHEN @rebuild THEN NULL ELSE built_at END WHERE id = 1", ct,
            ("fields", fields), ("rebuild", rebuild)).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task MarkBuiltAsync(DateTimeOffset at, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand("UPDATE vector_meta SET built_at = $1 WHERE id = 1");
        command.Parameters.Add(new NpgsqlParameter { Value = at.UtcDateTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The published documents of <paramref name="ids"/>, or a page of all of them by entry id after <paramref name="after"/>.</summary>
    public async Task<IReadOnlyList<PublishedText>> ReadPublishedAsync(IReadOnlyCollection<Guid>? ids, Guid? after, int limit, CancellationToken ct)
    {
        var sql = ids is not null
            ? "SELECT site_id, entry_id, locale, type, visibility, doc::text FROM published_documents WHERE entry_id = ANY($1)"
            : """
              SELECT site_id, entry_id, locale, type, visibility, doc::text FROM published_documents
              WHERE entry_id IN (SELECT DISTINCT entry_id FROM published_documents WHERE $1::uuid IS NULL OR entry_id > $1 ORDER BY entry_id LIMIT $2)
              ORDER BY entry_id, locale
              """;
        await using var command = _dataSource.CreateCommand(sql);
        if (ids is not null)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = ids.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
        }
        else
        {
            command.Parameters.Add(new NpgsqlParameter { Value = after.HasValue ? after.Value : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            command.Parameters.Add(new NpgsqlParameter { Value = limit, NpgsqlDbType = NpgsqlDbType.Integer });
        }
        var rows = new List<PublishedText>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new PublishedText(reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5)));
        }
        return rows;
    }

    /// <summary>The stored embeddings of chunks with these text hashes (any document's: the same text has the same embedding under one model).</summary>
    public async Task<Dictionary<string, float[]>> EmbeddingsAsync(IReadOnlyCollection<byte[]> hashes, CancellationToken ct)
    {
        var found = new Dictionary<string, float[]>(StringComparer.Ordinal);
        if (hashes.Count == 0)
        {
            return found;
        }
        await using var command = _dataSource.CreateCommand("SELECT DISTINCT ON (text_hash) text_hash, embedding::text FROM vector_chunks WHERE text_hash = ANY($1)");
        command.Parameters.Add(new NpgsqlParameter { Value = hashes.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea });
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            found[Convert.ToHexString((byte[])reader.GetValue(0))] = Parse(reader.GetString(1));
        }
        return found;
    }

    /// <summary>
    /// Replaces the chunks of <paramref name="entries"/> with <paramref name="chunks"/> in one transaction (an entry with no
    /// chunks any more, unpublished or empty, loses them); with <paramref name="sweep"/>, also removes the chunks of every
    /// document no longer published.
    /// </summary>
    public async Task ReplaceAsync(string extensionSchema, IReadOnlyCollection<Guid> entries, IReadOnlyList<VectorChunk> chunks, bool sweep, CancellationToken ct)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (var delete = new NpgsqlCommand("DELETE FROM vector_chunks WHERE entry_id = ANY($1)", connection, transaction))
        {
            delete.Parameters.Add(new NpgsqlParameter { Value = entries.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        if (chunks.Count > 0)
        {
            var count = chunks.Count;
            var siteIds = new object?[count];
            var entryIds = new Guid[count];
            var locales = new string[count];
            var chunkIndexes = new int[count];
            var types = new string[count];
            var visibilities = new string[count];
            var hashes = new byte[count][];
            var vectors = new string[count];
            for (var i = 0; i < count; i++)
            {
                var chunk = chunks[i];
                siteIds[i] = (object?)chunk.SiteId ?? DBNull.Value;
                entryIds[i] = chunk.EntryId;
                locales[i] = chunk.Locale;
                chunkIndexes[i] = chunk.Chunk;
                types[i] = chunk.Type;
                visibilities[i] = chunk.Visibility;
                hashes[i] = chunk.TextHash;
                vectors[i] = Postgres.SearchVectors.Literal(chunk.Embedding);
            }
            await using var insert = new NpgsqlCommand($"""
                INSERT INTO vector_chunks (site_id, entry_id, locale, chunk, type, visibility, text_hash, embedding)
                SELECT s, e, l, c, t, v, h, x::{Ident(extensionSchema)}.vector
                FROM unnest($1::text[], $2::uuid[], $3::text[], $4::int[], $5::text[], $6::text[], $7::bytea[], $8::text[]) AS u(s, e, l, c, t, v, h, x)
                ON CONFLICT DO NOTHING
                """, connection, transaction);
            insert.Parameters.Add(new NpgsqlParameter { Value = siteIds, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = entryIds, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
            insert.Parameters.Add(new NpgsqlParameter { Value = locales, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = chunkIndexes, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
            insert.Parameters.Add(new NpgsqlParameter { Value = types, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = visibilities, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = hashes, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea });
            insert.Parameters.Add(new NpgsqlParameter { Value = vectors, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        if (sweep)
        {
            await ExecuteAsync(connection, transaction, """
                DELETE FROM vector_chunks k WHERE NOT EXISTS (
                    SELECT 1 FROM published_documents d WHERE d.entry_id = k.entry_id AND d.locale = k.locale AND d.site_id IS NOT DISTINCT FROM k.site_id)
                """, ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>How many chunks are stored (for tests and status).</summary>
    public async Task<long> CountAsync(CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand("SELECT count(*) FROM vector_chunks");
        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private static float[] Parse(string text)
    {
        var trimmed = text.AsSpan().Trim("[]");
        if (trimmed.IsEmpty)
        {
            return [];
        }
        var values = new List<float>();
        var start = 0;
        while (start <= trimmed.Length)
        {
            var comma = trimmed[start..].IndexOf(',');
            var end = comma < 0 ? trimmed.Length : start + comma;
            var part = trimmed[start..end];
            if (!part.IsEmpty)
            {
                if (!float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                {
                    throw new FormatException("An embedding in the index isn't a list of numbers.");
                }
                values.Add(value);
            }
            if (comma < 0)
            {
                break;
            }
            start = end + 1;
        }
        return [.. values];
    }

    private static string Ident(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, @"^[a-z_][a-z0-9_]*\z") ? name : "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await _dataSource.DisposeAsync().ConfigureAwait(false);
}
