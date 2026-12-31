using Aronia.Problems;
using Npgsql;
using Aronia.Storage;

namespace Aronia.Postgres;

internal sealed class PostgresSchemaStore(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, PendingWrites writes, Func<PostgresContentStore> content)
    : PostgresStoreBase(connection, transaction, writes), ISchemaStore
{
    private readonly long _schemaLockKey = Migrator.LockKey("aronia:schema:" + schema);

    public async ValueTask AcquireSchemaLockAsync(Action? waits, CancellationToken ct)
    {
        await using (var free = await CommandAsync(ct, $"SELECT pg_try_advisory_xact_lock({_schemaLockKey})").ConfigureAwait(false))
        {
            if (await free.ExecuteScalarAsync(ct).ConfigureAwait(false) is true)
            {
                return;
            }
        }
        waits?.Invoke();
        await using var command = await CommandAsync(ct, $"SELECT pg_advisory_xact_lock({_schemaLockKey})").ConfigureAwait(false);
        command.CommandTimeout = 0;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public ValueTask<SchemaRevisionRow?> GetLatestRevisionAsync(CancellationToken ct) =>
        SingleAsync(
            "SELECT id, number, hash, manifest::text, plan::text, applied_at, applied_by, history::text FROM schema_revisions ORDER BY number DESC LIMIT 1",
            r => new SchemaRevisionRow(r.GetGuid(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetTime(5), r.GetActor(6)) { HistoryJson = r.GetText(7) },
            ct);

    public async ValueTask<IReadOnlyList<(string Hash, int Number)>> GetRevisionsAsync(CancellationToken ct) =>
        await ListAsync("SELECT hash, number FROM schema_revisions ORDER BY number", r => (r.GetString(0), r.GetInt32(1)), ct).ConfigureAwait(false);

    public async ValueTask<bool> HasRevisionAsync(string hash, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, "SELECT EXISTS (SELECT 1 FROM schema_revisions WHERE hash = $1)", Sql.Text(hash));
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask InsertRevisionAsync(SchemaRevisionRow revision, CancellationToken ct) =>
        await ExecuteAsync(
            "INSERT INTO schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by, history) VALUES ($1, $2, $3, $4, $5, $6, $7, $8)",
            ct, Sql.Uuid(revision.Id), Sql.Int(revision.Number), Sql.Text(revision.Hash), Sql.Jsonb(revision.ManifestJson),
            Sql.Jsonb(revision.PlanJson), Sql.Time(revision.AppliedAt), Sql.Actor(revision.AppliedBy), Sql.Jsonb(revision.HistoryJson ?? "{}")).ConfigureAwait(false);

    public async ValueTask UpsertSitesAsync(IReadOnlyList<SiteRow> sites, CancellationToken ct)
    {
        var changed = new List<string>();
        foreach (var site in sites)
        {
            // A site's default locale and place decide entries.find's title keys: when one changes, the
            // keys of its entries and of the shared entries (the first site's default locale is theirs) are written again.
            await using (var command = await CommandAsync(ct,
                "SELECT default_locale IS DISTINCT FROM $2 OR ordinal IS DISTINCT FROM $3 FROM sites WHERE id = $1",
                Sql.Text(site.Id), Sql.Text(site.DefaultLocale), Sql.Int(site.Ordinal)))
            {
                if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true)
                {
                    changed.Add(site.Id);
                }
            }
            await ExecuteAsync(
                "INSERT INTO sites (id, config_hash, updated_at, default_locale, ordinal) VALUES ($1, $2, $3, $4, $5) " +
                "ON CONFLICT (id) DO UPDATE SET config_hash = EXCLUDED.config_hash, updated_at = EXCLUDED.updated_at, " +
                "default_locale = EXCLUDED.default_locale, ordinal = EXCLUDED.ordinal " +
                "WHERE (sites.config_hash, sites.default_locale, sites.ordinal) IS DISTINCT FROM (EXCLUDED.config_hash, EXCLUDED.default_locale, EXCLUDED.ordinal)",
                ct, Sql.Text(site.Id), Sql.Text(site.ConfigHash), Sql.Time(site.UpdatedAt), Sql.Text(site.DefaultLocale), Sql.Int(site.Ordinal)).ConfigureAwait(false);
        }
        // Sites the code no longer declares keep their row, without a place.
        if (await ExecuteAsync("UPDATE sites SET ordinal = NULL WHERE ordinal IS NOT NULL AND NOT (id = ANY ($1))", ct, Sql.TextArray(sites.Select(s => s.Id))).ConfigureAwait(false) > 0)
        {
            changed.Add("");
        }
        if (changed.Count > 0)
        {
            // Re-keyed at commit, under the find-keys lock held exclusively (PostgresContentStore.RefreshFindKeysAsync): a
            // schema apply may hold entry, changeset and row locks by now, and the find-keys lock comes after all of them
            // (ADR 0022's lock order), or this refresh could wait for a writer that waits for one of them.
            content().TouchFindKeySites(changed);
        }
    }

    public async ValueTask<StoredSites> GetStoredSitesAsync(CancellationToken ct)
    {
        var rows = await ListAsync(
            "SELECT 'site', id, config_hash, updated_at, default_locale, ordinal FROM sites " +
            "UNION ALL SELECT 'locale', code, NULL, NULL, NULL, NULL FROM locales " +
            "UNION ALL SELECT 'treeType', type, NULL, NULL, NULL, NULL FROM tree_types",
            r => (Kind: r.GetString(0), Row: new SiteRow(r.GetString(1), r.GetText(2) ?? "", r.IsDBNull(3) ? default : r.GetTime(3)) { DefaultLocale = r.GetText(4), Ordinal = r.IsDBNull(5) ? null : r.GetInt32(5) }),
            ct).ConfigureAwait(false);
        return new StoredSites([.. rows.Where(r => r.Kind == "site").Select(r => r.Row)], [.. rows.Where(r => r.Kind == "locale").Select(r => r.Row.Id)],
            [.. rows.Where(r => r.Kind == "treeType").Select(r => r.Row.Id)]);
    }

    public async ValueTask SyncTreeTypesAsync(IReadOnlyList<string> types, CancellationToken ct)
    {
        var changed = new List<string>();
        await using (var command = await CommandAsync(ct,
            "SELECT coalesce(array_agg(x.type), '{}') FROM ((SELECT unnest($1::text[]) EXCEPT SELECT type FROM tree_types) UNION (SELECT type FROM tree_types EXCEPT SELECT unnest($1::text[]))) x(type)",
            Sql.TextArray(types)))
        {
            changed.AddRange((string[])(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!);
        }
        if (changed.Count == 0)
        {
            return;
        }
        await ExecuteAsync("DELETE FROM tree_types WHERE NOT (type = ANY ($1))", ct, Sql.TextArray(types)).ConfigureAwait(false);
        await ExecuteAsync("INSERT INTO tree_types (type) SELECT unnest($1::text[]) ON CONFLICT DO NOTHING", ct, Sql.TextArray(types)).ConfigureAwait(false);
        // As for a site's refresh above: re-keyed at commit, exclusively.
        content().TouchFindKeyTreeTypes(changed);
    }

    /// <summary>Postgres's built-in text-search configurations by language subtag.</summary>
    private static readonly Dictionary<string, string> FtsConfigs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ar"] = "arabic", ["hy"] = "armenian", ["eu"] = "basque", ["ca"] = "catalan", ["da"] = "danish", ["nl"] = "dutch", ["en"] = "english",
        ["fi"] = "finnish", ["fr"] = "french", ["de"] = "german", ["el"] = "greek", ["hi"] = "hindi", ["hu"] = "hungarian", ["id"] = "indonesian",
        ["ga"] = "irish", ["it"] = "italian", ["lt"] = "lithuanian", ["ne"] = "nepali", ["nb"] = "norwegian", ["nn"] = "norwegian", ["no"] = "norwegian",
        ["pt"] = "portuguese", ["ro"] = "romanian", ["ru"] = "russian", ["sr"] = "serbian", ["es"] = "spanish", ["sv"] = "swedish", ["ta"] = "tamil",
        ["tr"] = "turkish", ["yi"] = "yiddish",
    };

    public async ValueTask UpsertLocalesAsync(IReadOnlyList<string> locales, CancellationToken ct)
    {
        foreach (var locale in locales)
        {
            var language = locale.Split('-', '_')[0];
            var config = FtsConfigs.TryGetValue(language, out var name) ? name : "simple";
            await ExecuteAsync(
                "INSERT INTO locales (code, fts_config) SELECT $1, coalesce((SELECT c.oid::regconfig FROM pg_ts_config c WHERE c.cfgname = $2 LIMIT 1), 'simple'::regconfig) " +
                "ON CONFLICT (code) DO NOTHING",
                ct, Sql.Text(locale), Sql.Text(config)).ConfigureAwait(false);
        }
    }

    public async ValueTask CreateFieldIndexAsync(string name, string type, string field, string method, bool sortKey, CancellationToken ct)
    {
        // Type and field keys are identifiers (ARN0008) and the name is derived from them; DDL takes no parameters, so they are quoted into it.
        // Scalars index JSON null as SQL NULL (DocumentSql.Scalar), the expressions queries read them with, so null and missing values sort alike.
        // A sortable text field's key index is on its bounded sort key (COLLATE "C", docs/spec/05-storage.md#sort-keys-497), then the entry id.
        var sql = method == "gin"
            ? $"CREATE INDEX IF NOT EXISTS {DocumentSql.Identifier(name)} ON published_documents USING gin ({DocumentSql.Field(field, "doc")} jsonb_path_ops) WHERE type = {DocumentSql.Literal(type)}"
            : sortKey
                ? $"CREATE INDEX IF NOT EXISTS {DocumentSql.Identifier(name)} ON published_documents (site_id, locale, {DocumentSql.SortKey(field, null)}, entry_id) WHERE type = {DocumentSql.Literal(type)}"
                : $"CREATE INDEX IF NOT EXISTS {DocumentSql.Identifier(name)} ON published_documents (site_id, locale, ({DocumentSql.Scalar(field, "doc")})) WHERE type = {DocumentSql.Literal(type)}";
        try
        {
            await using var command = await CommandAsync(ct, sql).ConfigureAwait(false);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (UniqueViolations.IsIndexRowTooLong(ex))
        {
            // The plan found no published text that is too long, but Postgres also indexes the rows from before one was shortened, for as long as
            // a snapshot from before that is held in this database. A snapshot is as old as the oldest transaction with an id (one that writes) in
            // any database of the server, so those count too; what only reads in another database doesn't.
            throw new ProblemException(Fail.Conflict(ConflictReason.ConcurrentChange,
                $"The index of '{type}.{field}' can't be made yet: a text that was too long for it was shortened, and a transaction that began before that is still open.",
                "Nothing was changed. Wait for what has run since then to end (a long query or a backup of this database, or a transaction that writes in any database of the server), then try again.").Problem) { RunAgain = true };
        }
    }

    public async ValueTask DropFieldIndexAsync(string name, CancellationToken ct) =>
        await ExecuteAsync($"DROP INDEX IF EXISTS {DocumentSql.Identifier(name)}", ct).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<string>> GetFieldIndexesAsync(CancellationToken ct) =>
        await ListAsync("SELECT indexname FROM pg_indexes WHERE schemaname = $1 AND (indexname LIKE 'aronia\\_f\\_%' OR indexname LIKE 'aronia\\_s\\_%') ORDER BY indexname",
            r => r.GetString(0), ct, Sql.Text(schema)).ConfigureAwait(false);

    public async ValueTask RecordContentMigrationAsync(string id, Guid changesetId, DateTimeOffset at, Aronia.Operations.ActorRef by, CancellationToken ct) =>
        await ExecuteAsync(
            "INSERT INTO content_migrations (id, changeset_id, applied_at, applied_by) VALUES ($1, $2, $3, $4) ON CONFLICT (id) DO UPDATE SET changeset_id = EXCLUDED.changeset_id",
            ct, Sql.Text(id), Sql.Uuid(changesetId), Sql.Time(at), Sql.Actor(by)).ConfigureAwait(false);

    public async ValueTask<Guid?> GetContentMigrationAsync(string id, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, "SELECT changeset_id FROM content_migrations WHERE id = $1", Sql.Text(id));
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as Guid?;
    }

    public async ValueTask PutSchemaApprovalAsync(SchemaApprovalRow approval, CancellationToken ct) =>
        await ExecuteAsync("""
            INSERT INTO schema_approvals (plan_hash, from_hash, to_hash, approver, method, approved_at) VALUES ($1, $2, $3, $4, $5, $6)
            ON CONFLICT (plan_hash) DO UPDATE SET approver = EXCLUDED.approver, method = EXCLUDED.method, approved_at = EXCLUDED.approved_at
            """, ct, Sql.Text(approval.PlanHash), Sql.Text(approval.FromHash), Sql.Text(approval.ToHash), Sql.NullableFullActor(approval.Approver), Sql.Text(approval.Method),
            Sql.Time(approval.ApprovedAt)).ConfigureAwait(false);

    private const string ApprovalColumns = "plan_hash, from_hash, to_hash, approver::text, method, approved_at";

    private static SchemaApprovalRow MapApproval(NpgsqlDataReader r) =>
        new(r.GetString(0), r.GetText(1), r.GetString(2), r.GetFullActor(3), r.GetString(4), r.GetTime(5));

    public ValueTask<SchemaApprovalRow?> GetSchemaApprovalAsync(string planHash, CancellationToken ct) =>
        SingleAsync($"SELECT {ApprovalColumns} FROM schema_approvals WHERE plan_hash = $1", MapApproval, ct, Sql.Text(planHash));

    public async ValueTask<IReadOnlyList<SchemaApprovalRow>> GetSchemaApprovalsFromAsync(string? fromHash, CancellationToken ct) =>
        await ListAsync($"SELECT {ApprovalColumns} FROM schema_approvals WHERE from_hash IS NOT DISTINCT FROM $1 ORDER BY approved_at DESC LIMIT 20", MapApproval, ct,
            Sql.Text(fromHash)).ConfigureAwait(false);

    private const string DocumentColumns = "id, document, operations, registered_at, registered_by, schema_hash";

    private static GraphQLDocumentRow MapDocument(NpgsqlDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetFieldValue<string[]>(2), r.GetTime(3), r.GetActor(4), r.GetString(5));

    public async ValueTask<IReadOnlyList<string>> AddGraphQLDocumentsAsync(IReadOnlyList<GraphQLDocumentRow> documents, CancellationToken ct)
    {
        var added = new List<string>();
        foreach (var document in documents)
        {
            added.AddRange(await ListAsync($"INSERT INTO graphql_documents ({DocumentColumns}) VALUES ($1, $2, $3, $4, $5, $6) ON CONFLICT (id) DO NOTHING RETURNING id",
                r => r.GetString(0), ct, Sql.Text(document.Id), Sql.Text(document.Document), Sql.TextArray(document.Operations), Sql.Time(document.RegisteredAt),
                Sql.Actor(document.RegisteredBy), Sql.Text(document.SchemaHash)).ConfigureAwait(false));
        }
        return added;
    }

    public async ValueTask<IReadOnlyList<GraphQLDocumentRow>> GetGraphQLDocumentsAsync(IReadOnlyCollection<string> ids, CancellationToken ct) =>
        await ListAsync($"SELECT {DocumentColumns} FROM graphql_documents WHERE id = ANY($1) ORDER BY id", MapDocument, ct, Sql.TextArray(ids)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<GraphQLDocumentRow>> ListGraphQLDocumentsAsync(int limit, (DateTimeOffset RegisteredAt, string Id)? after, CancellationToken ct) =>
        await ListAsync($"SELECT {DocumentColumns} FROM graphql_documents WHERE ($2::timestamptz IS NULL OR (registered_at, id) < ($2, $3)) ORDER BY registered_at DESC, id DESC LIMIT $1",
            MapDocument, ct, Sql.Int(limit), Sql.Time(after?.RegisteredAt), Sql.Text(after?.Id)).ConfigureAwait(false);
}
