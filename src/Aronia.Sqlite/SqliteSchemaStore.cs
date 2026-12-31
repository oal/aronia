using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Sqlite;

internal sealed partial class SqliteSchemaStore(SqliteSession session, SqliteContentStore content) : SqliteStoreBase(session), ISchemaStore
{
    public async ValueTask AcquireSchemaLockAsync(Action? waits, CancellationToken ct)
    {
        if (!await Session.TryBecomeWriterAsync(ct).ConfigureAwait(false))
        {
            waits?.Invoke();
            await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        }
    }

    public ValueTask<SchemaRevisionRow?> GetLatestRevisionAsync(CancellationToken ct) =>
        SingleAsync(
            "SELECT id, number, hash, manifest, plan, applied_at, applied_by, history FROM schema_revisions ORDER BY number DESC LIMIT 1",
            r => new SchemaRevisionRow(r.GetGuid(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetTime(5), r.GetActor(6)) { HistoryJson = r.GetText(7) },
            ct);

    public async ValueTask<IReadOnlyList<(string Hash, int Number)>> GetRevisionsAsync(CancellationToken ct) =>
        await ListAsync("SELECT hash, number FROM schema_revisions ORDER BY number", r => (r.GetString(0), r.GetInt32(1)), ct).ConfigureAwait(false);

    public async ValueTask<bool> HasRevisionAsync(string hash, CancellationToken ct) =>
        (await ListAsync("SELECT 1 FROM schema_revisions WHERE hash = $1 LIMIT 1", r => r.GetInt32(0), ct, Sql.Text(hash)).ConfigureAwait(false)).Count > 0;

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
            if ((await ListAsync("SELECT 1 FROM sites WHERE id = $1 AND (default_locale IS NOT $2 OR ordinal IS NOT $3)", r => r.GetInt32(0), ct,
                Sql.Text(site.Id), Sql.Text(site.DefaultLocale), Sql.Int(site.Ordinal)).ConfigureAwait(false)).Count > 0)
            {
                changed.Add(site.Id);
            }
            await ExecuteAsync(
                "INSERT INTO sites (id, config_hash, updated_at, default_locale, ordinal) VALUES ($1, $2, $3, $4, $5) " +
                "ON CONFLICT (id) DO UPDATE SET config_hash = EXCLUDED.config_hash, updated_at = EXCLUDED.updated_at, " +
                "default_locale = EXCLUDED.default_locale, ordinal = EXCLUDED.ordinal " +
                "WHERE (sites.config_hash, sites.default_locale, sites.ordinal) IS DISTINCT FROM (EXCLUDED.config_hash, EXCLUDED.default_locale, EXCLUDED.ordinal)",
                ct, Sql.Text(site.Id), Sql.Text(site.ConfigHash), Sql.Time(site.UpdatedAt), Sql.Text(site.DefaultLocale), Sql.Int(site.Ordinal)).ConfigureAwait(false);
        }
        // Sites the code no longer declares keep their row, without a place.
        if (await ExecuteAsync("UPDATE sites SET ordinal = NULL WHERE ordinal IS NOT NULL AND NOT (id IN (SELECT value FROM json_each($1)))", ct, Sql.TextArray(sites.Select(s => s.Id))).ConfigureAwait(false) > 0)
        {
            changed.Add("");
        }
        if (changed.Count > 0)
        {
            content.TouchFindKeySites(changed);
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
        var stored = await ListAsync("SELECT type FROM tree_types", r => r.GetString(0), ct).ConfigureAwait(false);
        var changed = types.Except(stored).Union(stored.Except(types)).ToList();
        if (changed.Count == 0)
        {
            return;
        }
        await ExecuteAsync("DELETE FROM tree_types WHERE NOT (type IN (SELECT value FROM json_each($1)))", ct, Sql.TextArray(types)).ConfigureAwait(false);
        await ExecuteAsync("INSERT INTO tree_types (type) SELECT value FROM json_each($1) WHERE true ON CONFLICT DO NOTHING", ct, Sql.TextArray(types)).ConfigureAwait(false);
        // As for a site's refresh above: re-keyed at commit, exclusively.
        content.TouchFindKeyTreeTypes(changed);
    }

    /// <summary>The text-search configuration of each language, by Postgres's names: a language without one is <c>simple</c> (<see cref="SearchText"/>).</summary>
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
            await ExecuteAsync("INSERT INTO locales (code, fts_config) VALUES ($1, $2) ON CONFLICT (code) DO NOTHING", ct, Sql.Text(locale),
                Sql.Text(FtsConfigs.GetValueOrDefault(locale.Split('-', '_')[0], SearchText.Simple))).ConfigureAwait(false);
        }
    }

    public async ValueTask CreateFieldIndexAsync(string name, string type, string field, string method, bool sortKey, CancellationToken ct)
    {
        // SQLite has no index over the values inside a JSON list (Postgres's GIN): a filter on a reference or a list reads the
        // type's documents of the site and locale, which is what the index narrows it to.
        // A scalar's index goes on with what a listing sorted by it needs: the order among equal values, and who may see each.
        // A sortable text field's key index is on its bounded sort key (COLLATE BINARY, docs/spec/05-storage.md#sort-keys-497), then the entry id.
        var scalar = method != "gin";
        var expression = sortKey ? DocumentSql.SortKey(field, null) : DocumentSql.Scalar(field, "doc");
        var columns = scalar ? $"site_id, locale, {expression}, entry_id, visibility" : "site_id, locale";
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        Session.Write(db =>
        {
            db.Run($"CREATE INDEX IF NOT EXISTS {DocumentSql.Identifier(name)} ON published_documents ({columns}) WHERE type = {DocumentSql.Literal(type)}");
            Statistics.Add(db, "published_documents", name, Statistics.OfField(scalar));
            return true;
        });
        Session.Wrote = true;
    }

    public async ValueTask DropFieldIndexAsync(string name, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        Session.Write(db =>
        {
            db.Run($"DROP INDEX IF EXISTS {DocumentSql.Identifier(name)}");
            return true;
        });
        Session.Wrote = true;
    }

    public async ValueTask<IReadOnlyList<string>> GetFieldIndexesAsync(CancellationToken ct) =>
        await ListAsync("SELECT name FROM sqlite_schema WHERE type = 'index' AND (name LIKE 'aronia\\_f\\_%' ESCAPE '\\' OR name LIKE 'aronia\\_s\\_%' ESCAPE '\\') ORDER BY name", r => r.GetString(0), ct).ConfigureAwait(false);

    public async ValueTask RecordContentMigrationAsync(string id, Guid changesetId, DateTimeOffset at, ActorRef by, CancellationToken ct) =>
        await ExecuteAsync(
            "INSERT INTO content_migrations (id, changeset_id, applied_at, applied_by) VALUES ($1, $2, $3, $4) ON CONFLICT (id) DO UPDATE SET changeset_id = excluded.changeset_id",
            ct, Sql.Text(id), Sql.Uuid(changesetId), Sql.Time(at), Sql.Actor(by)).ConfigureAwait(false);

    public async ValueTask<Guid?> GetContentMigrationAsync(string id, CancellationToken ct) =>
        (await ListAsync("SELECT changeset_id FROM content_migrations WHERE id = $1", r => (Guid?)r.GetGuid(0), ct, Sql.Text(id)).ConfigureAwait(false)).FirstOrDefault();

    public async ValueTask PutSchemaApprovalAsync(SchemaApprovalRow approval, CancellationToken ct) =>
        await ExecuteAsync("""
            INSERT INTO schema_approvals (plan_hash, from_hash, to_hash, approver, method, approved_at) VALUES ($1, $2, $3, $4, $5, $6)
            ON CONFLICT (plan_hash) DO UPDATE SET approver = excluded.approver, method = excluded.method, approved_at = excluded.approved_at
            """, ct, Sql.Text(approval.PlanHash), Sql.Text(approval.FromHash), Sql.Text(approval.ToHash), Sql.NullableFullActor(approval.Approver), Sql.Text(approval.Method),
            Sql.Time(approval.ApprovedAt)).ConfigureAwait(false);

    private const string ApprovalColumns = "plan_hash, from_hash, to_hash, approver, method, approved_at";

    private static SchemaApprovalRow MapApproval(SqliteDataReader r) =>
        new(r.GetString(0), r.GetText(1), r.GetString(2), r.GetFullActor(3), r.GetString(4), r.GetTime(5));

    public ValueTask<SchemaApprovalRow?> GetSchemaApprovalAsync(string planHash, CancellationToken ct) =>
        SingleAsync($"SELECT {ApprovalColumns} FROM schema_approvals WHERE plan_hash = $1", MapApproval, ct, Sql.Text(planHash));

    public async ValueTask<IReadOnlyList<SchemaApprovalRow>> GetSchemaApprovalsFromAsync(string? fromHash, CancellationToken ct) =>
        await ListAsync($"SELECT {ApprovalColumns} FROM schema_approvals WHERE from_hash IS $1 ORDER BY approved_at DESC, plan_hash LIMIT 20", MapApproval, ct,
            Sql.Text(fromHash)).ConfigureAwait(false);

    private const string DocumentColumns = "id, document, operations, registered_at, registered_by, schema_hash";

    private static GraphQLDocumentRow MapDocument(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetTexts(2), r.GetTime(3), r.GetActor(4), r.GetString(5));

    public async ValueTask<IReadOnlyList<string>> AddGraphQLDocumentsAsync(IReadOnlyList<GraphQLDocumentRow> documents, CancellationToken ct)
    {
        var added = new List<string>();
        foreach (var document in documents)
        {
            added.AddRange(await WriteListAsync($"INSERT INTO graphql_documents ({DocumentColumns}) VALUES ($1, $2, $3, $4, $5, $6) ON CONFLICT (id) DO NOTHING RETURNING id",
                r => r.GetString(0), ct, Sql.Text(document.Id), Sql.Text(document.Document), Sql.TextArray(document.Operations), Sql.Time(document.RegisteredAt),
                Sql.Actor(document.RegisteredBy), Sql.Text(document.SchemaHash)).ConfigureAwait(false));
        }
        return added;
    }

    public async ValueTask<IReadOnlyList<GraphQLDocumentRow>> GetGraphQLDocumentsAsync(IReadOnlyCollection<string> ids, CancellationToken ct) =>
        await ListAsync($"SELECT {DocumentColumns} FROM graphql_documents WHERE id IN (SELECT value FROM json_each($1)) ORDER BY id", MapDocument, ct, Sql.TextArray(ids)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<GraphQLDocumentRow>> ListGraphQLDocumentsAsync(int limit, (DateTimeOffset RegisteredAt, string Id)? after, CancellationToken ct) =>
        await ListAsync($"SELECT {DocumentColumns} FROM graphql_documents WHERE ($2 IS NULL OR (registered_at, id) < ($2, $3)) ORDER BY registered_at DESC, id DESC LIMIT $1",
            MapDocument, ct, Sql.Int(limit), Sql.Time(after?.RegisteredAt), Sql.Text(after?.Id)).ConfigureAwait(false);
}
