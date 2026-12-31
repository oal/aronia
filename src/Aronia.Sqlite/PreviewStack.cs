using Microsoft.Data.Sqlite;
using Aronia.Content;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>
/// A preview stack as SQL reads it. Its layers and its overlay are put in the connection's temporary tables for a read, and
/// stay for the request's next ones where they may (<see cref="Keeps"/>). Temporary views over them answer as the published
/// tables do, so statements stay the same text whatever the stack: <c>stack_documents</c> and <c>stack_routes</c> are the
/// published rows no layer touches (<c>priority</c> 0) and the stack's own (<c>stack_own_documents</c>, <c>stack_own_routes</c>:
/// the highest layer's per site, entry and locale, or the overlay's), whose number follows the stack, not the site.
/// </summary>
internal static class PreviewStack
{
    private static string AnyLayer(string table, string row, string more = "") => $"""
        EXISTS (SELECT 1 FROM temp.stack_layers l CROSS JOIN main.{table} x ON x.layer_id = l.id AND coalesce(x.site_id, '') = coalesce({row}.site_id, '')
                AND x.entry_id = {row}.entry_id AND x.locale = {row}.locale{more})
        """;

    /// <summary>The same for routes: their index is by entry.</summary>
    private static string AnyRoute(string row, string more = "") => $"""
        EXISTS (SELECT 1 FROM main.draft_routes x JOIN temp.stack_layers l ON l.id = x.layer_id
                WHERE x.entry_id = {row}.entry_id AND x.site_id = {row}.site_id AND x.locale = {row}.locale AND x.kind = 'canonical'{more})
        """;

    /// <summary>
    /// That no layer has a row of a published document's key (<c>d</c>), nor the overlay: a merged overlay's keys are drafted
    /// keys, but a version overlay's (ADR 0037) replace published rows.
    /// </summary>
    public static string Untouched { get; } = "NOT " + AnyLayer("draft_documents", "d")
        + " AND NOT EXISTS (SELECT 1 FROM temp.stack_overlay_documents o WHERE o.entry_id = d.entry_id AND o.locale = d.locale AND o.site_id IS d.site_id)";

    /// <summary>That no layer touches a published canonical route (<c>r</c>).</summary>
    public static string UntouchedRoute { get; } = $"""
        NOT {AnyLayer("draft_documents", "r")} AND NOT {AnyRoute("r")}
        AND NOT EXISTS (SELECT 1 FROM temp.stack_overlay_routes o WHERE o.entry_id = r.entry_id AND o.site_id = r.site_id AND o.locale = r.locale)
        """;

    private const string Columns = "site_id, entry_id, locale, type, visibility, sort_keys, doc, published_at", Read = Columns + ", head";

    private static readonly string[] Schema =
    [
        "CREATE TEMP TABLE stack_layers (id TEXT PRIMARY KEY, n INTEGER NOT NULL) WITHOUT ROWID",
        $"CREATE TEMP TABLE stack_overlay_documents ({Columns}, tombstone, priority, head GENERATED ALWAYS AS ({DocumentHead.Sql}) STORED)",
        "CREATE INDEX temp.stack_overlay_documents_entry ON stack_overlay_documents (entry_id)",
        "CREATE TEMP TABLE stack_overlay_routes (site_id, locale, path, entry_id, anchor_key, anchor_entry_id, anchor_path)",
        "CREATE INDEX temp.stack_overlay_routes_entry ON stack_overlay_routes (entry_id)",
        $"""
        CREATE TEMP VIEW stack_own_documents AS
        SELECT {Read}, priority FROM temp.stack_overlay_documents WHERE NOT tombstone
        UNION ALL
        SELECT d.site_id, d.entry_id, d.locale, d.type, d.visibility, d.sort_keys, d.doc, d.published_at, d.head, own.n
        FROM temp.stack_layers own CROSS JOIN main.draft_documents d ON d.layer_id = own.id
        WHERE NOT d.tombstone AND NOT {AnyLayer("draft_documents", "d", " AND l.n > own.n")}
          AND NOT EXISTS (SELECT 1 FROM temp.stack_overlay_documents o WHERE o.entry_id = d.entry_id AND o.locale = d.locale AND o.site_id IS d.site_id)
        """,
        $"""
        CREATE TEMP VIEW stack_documents AS
        SELECT d.site_id, d.entry_id, d.locale, d.type, d.visibility, d.sort_keys, d.doc, d.published_at, d.head, 0 AS priority FROM main.published_documents d WHERE {Untouched}
        UNION ALL
        SELECT {Read}, priority FROM temp.stack_own_documents
        """,
        // A layer with a document of the page but no route there, or a route without a path (below a mount it has none of), hides
        // it. Within a layer, the page's own route wins over one derived for it (a draft write and a mount move in one layer at
        // once can leave both for a moment); of two derived ones, the newest counts.
        $"""
        CREATE TEMP VIEW stack_own_routes AS
        SELECT site_id, locale, path, entry_id, NULL AS created_at, anchor_key, anchor_entry_id, anchor_path, NULL AS id, NULL AS anchor_route_id
        FROM temp.stack_overlay_routes WHERE path IS NOT NULL
        UNION ALL
        SELECT r.site_id, r.locale, r.path, r.entry_id, r.created_at, r.anchor_key, r.anchor_entry_id,
               CASE WHEN r.anchor_key LIKE 'mount:%' THEN coalesce(
                   (SELECT m.path FROM main.draft_routes m WHERE m.layer_id = r.layer_id AND m.site_id = r.site_id AND m.locale = r.locale AND m.kind = 'mount' AND m.anchor_key = r.anchor_key LIMIT 1),
                   (SELECT m.path FROM main.routes m WHERE m.site_id = r.site_id AND m.locale = r.locale AND m.kind = 'mount' AND m.anchor_key = r.anchor_key LIMIT 1)) END,
               NULL, NULL
        FROM temp.stack_layers own CROSS JOIN main.draft_routes r ON r.layer_id = own.id
        WHERE r.kind = 'canonical' AND r.path <> '' AND NOT {AnyLayer("draft_documents", "r", " AND l.n > own.n")} AND NOT {AnyRoute("r", " AND (l.n, x.derived_from IS NULL, x.rowid) > (own.n, r.derived_from IS NULL, r.rowid)")}
          AND NOT EXISTS (SELECT 1 FROM temp.stack_overlay_routes o WHERE o.entry_id = r.entry_id AND o.site_id = r.site_id AND o.locale = r.locale)
        """,
        $"""
        CREATE TEMP VIEW stack_routes AS
        {RouteSql.Canonical.Replace("FROM routes r LEFT JOIN routes a", "FROM main.routes r LEFT JOIN main.routes a", StringComparison.Ordinal)} AND {UntouchedRoute}
        UNION ALL
        SELECT * FROM temp.stack_own_routes
        """,
    ];

    /// <summary>Where a source's documents are read (<see cref="Read"/>; a stack's with their <c>priority</c>).</summary>
    public static string Documents(ReadSource source) => source switch
    {
        PublishedSource => "published_documents",
        StackSource => "stack_documents",
        _ => throw new NotSupportedException($"The read source {source.GetType().Name} isn't supported."),
    };

    /// <summary>The most text of a merged overlay that a connection keeps between reads, in characters.</summary>
    private const int MaxKeptOverlay = 256 * 1024;

    /// <summary>
    /// Whether a connection may keep the stack in its temporary tables after a read: a request reads the same one many times, most often on
    /// one connection. A stored overlay is taken out again, as its rows may change, and so is a large one, as every connection could hold one.
    /// </summary>
    public static bool Keeps(StackSource stack) =>
        stack.Overlay is not { } overlay || (overlay.Stored is null && overlay.Documents.Sum(d => (long)(d.DocumentJson?.Length ?? 0)) <= MaxKeptOverlay);

    /// <summary>
    /// Puts a stack in the connection's temporary tables, for the reads until <see cref="Close"/> or until another is opened. The one that is there
    /// already stays: the same object, since equal stacks may have different overlays. The transaction that opens a stack to keep it must commit, or the
    /// connection be closed, as undoing it would undo the tables too.
    /// </summary>
    public static void Open(SqliteDb db, StackSource stack)
    {
        if (db.Stack is { } kept && kept.TryGetTarget(out var there) && ReferenceEquals(there, stack))
        {
            return;
        }
        if (db.HasStackTables)
        {
            Close(db);
        }
        else
        {
            foreach (var statement in Schema)
            {
                db.Run(statement);
            }
            db.HasStackTables = true;
        }
        for (var i = 0; i < stack.Layers.Count; i++)
        {
            // A layer named twice counts where it is highest.
            db.Execute("INSERT OR REPLACE INTO temp.stack_layers (id, n) VALUES ($1, $2)", Sql.Uuid(stack.Layers[i]), Sql.Int(i + 1));
        }
        if (stack.Overlay?.Stored is { } stored)
        {
            // A stored version overlay (ADR 0037): its rows are copied inside the database, one statement each, so the statements
            // read it as they read a merged overlay; nothing crosses into .NET.
            db.Execute($"INSERT INTO temp.stack_overlay_documents ({Columns}, tombstone, priority) SELECT {Columns}, tombstone, 1 FROM main.overlay_documents WHERE layer_id = $1",
                Sql.Uuid(stored));
            db.Execute("INSERT INTO temp.stack_overlay_routes SELECT site_id, locale, path, entry_id, anchor_key, anchor_entry_id, anchor_path FROM main.overlay_routes WHERE layer_id = $1",
                Sql.Uuid(stored));
        }
        foreach (var d in stack.Overlay?.Documents ?? [])
        {
            db.Execute($"INSERT INTO temp.stack_overlay_documents ({Columns}, tombstone, priority) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)",
                Sql.Text(d.SiteId), Sql.Uuid(d.EntryId), Sql.Text(d.Locale), Sql.Text(d.Type), Sql.Text(d.Visibility), Sql.Text(d.SortKeysJson), Sql.Jsonb(d.DocumentJson),
                Sql.Time(d.PublishedAt), Sql.Bool(d.Tombstone), Sql.Long(d.Priority));
        }
        foreach (var r in stack.Overlay?.Routes ?? [])
        {
            db.Execute("INSERT INTO temp.stack_overlay_routes VALUES ($1, $2, $3, $4, $5, $6, $7)", Sql.Text(r.SiteId), Sql.Text(r.Locale), Sql.Text(r.Path),
                Sql.Uuid(r.EntryId), Sql.Text(r.AnchorKey), Sql.Uuid(r.AnchorEntryId), Sql.Text(r.AnchorPath));
        }
        db.Stack = new WeakReference<StackSource>(stack);
    }

    public static void Close(SqliteDb db)
    {
        db.Stack = null;
        db.Execute("DELETE FROM temp.stack_layers");
        db.Execute("DELETE FROM temp.stack_overlay_documents");
        db.Execute("DELETE FROM temp.stack_overlay_routes");
    }

    /// <summary>The parent a stack's documents of an entry in a site name: the highest layer's, in any locale. Not found without a document.</summary>
    public static (bool Found, Guid? Parent) DocumentParent(SqliteDb db, string siteId, Guid entry)
    {
        var rows = db.List("SELECT d.head -> 'sys' ->> 'parent' FROM stack_documents d WHERE d.entry_id = $1 AND d.site_id = $2 ORDER BY d.priority DESC LIMIT 1",
            r => r.GetUuid(0), Sql.Uuid(entry), Sql.Text(siteId));
        return rows.Count == 0 ? (false, null) : (true, rows[0]);
    }

    /// <summary>
    /// Whether an entry is in the tree publishing the stack would leave: its parents reach a root. A page in a cycle the
    /// layers' moves make together (each accepted on its own) isn't, so it is no page's ancestor.
    /// </summary>
    public static bool InTree(SqliteDb db, string siteId, Guid entry)
    {
        var seen = new HashSet<Guid>();
        for (Guid? id = entry; id is { } page;)
        {
            if (!seen.Add(page) || DocumentParent(db, siteId, page) is not (true, var parent))
            {
                return false;
            }
            id = parent;
        }
        return true;
    }

    /// <summary>
    /// The pages below an entry in the stack's tree, level by level: the published placements no layer drafts, and the
    /// stack's drafted pages under the parent their highest document names.
    /// </summary>
    public static string Descendants(string ancestor, string site) => $"""
        WITH RECURSIVE drafted(entry_id, parent_id, priority) AS MATERIALIZED (
            SELECT entry_id, head -> 'sys' ->> 'parent', max(priority) FROM stack_own_documents WHERE site_id = {site} GROUP BY entry_id
        ),
        down(id) AS (
            SELECT {ancestor}
            UNION
            SELECT p.entry_id FROM down CROSS JOIN placements p ON p.site_id = {site} AND p.parent_id = down.id
            WHERE NOT EXISTS (SELECT 1 FROM temp.stack_layers l CROSS JOIN draft_documents x ON x.layer_id = l.id AND x.entry_id = p.entry_id)
            UNION
            SELECT c.entry_id FROM down CROSS JOIN drafted c ON c.parent_id = down.id
        )
        SELECT id FROM down WHERE id <> {ancestor}
        """;

    /// <summary>
    /// That an entry is one of <see cref="Descendants"/>, found from the entry up: each page's parent is the one its highest
    /// document in the stack names, or its published placement's when no layer drafts it.
    /// </summary>
    public static string IsBelow(string entry, string ancestor, string site) => $"""
        ({entry} <> {ancestor} AND {ancestor} IN (
            WITH RECURSIVE up(id) AS (
                SELECT {entry}
                UNION
                SELECT CASE WHEN EXISTS (SELECT 1 FROM temp.stack_layers l CROSS JOIN draft_documents x ON x.layer_id = l.id AND x.entry_id = up.id)
                       THEN (SELECT o.head -> 'sys' ->> 'parent' FROM stack_own_documents o WHERE o.entry_id = up.id AND o.site_id = {site} ORDER BY o.priority DESC LIMIT 1)
                       ELSE (SELECT p.parent_id FROM placements p WHERE p.entry_id = up.id AND p.site_id = {site}) END
                FROM up WHERE up.id IS NOT NULL
            )
            SELECT id FROM up))
        """;
}

/// <summary>
/// The stack's own rows of the navigation tree in a site and locale, at the sort keys publishing its layers in order would
/// give them (<see cref="StackPlacements"/>), and the published pages they replace.
/// </summary>
internal sealed class StackTree
{
    public sealed record Row(Guid Id, Guid? Parent, string Key, string Visibility);

    private readonly Dictionary<Guid, Row> _rows;
    private readonly ILookup<(bool Root, Guid Parent), Row> _children;
    private readonly List<string> _overridden;

    public StackTree(SqliteDb db, TreeQuery query)
    {
        var types = Sql.TextArray(query.TreeTypes);
        if (query.Source is StackSource { Overlay.Stored: { } stored })
        {
            // A version overlay (ADR 0037): its pages at the places stored with them, under the parent their document names.
            var keyed = db.List(
                """
                SELECT o.entry_id, o.head -> 'sys' ->> 'parent', o.visibility, o.sort_key FROM main.overlay_documents o
                WHERE o.layer_id = $1 AND o.site_id = $2 AND o.locale = $3 AND NOT o.tombstone AND o.type IN (SELECT value FROM json_each($4))
                """, r => new Row(r.GetGuid(0), r.GetUuid(1), r.GetText(3) ?? "~" + r.GetGuid(0), r.GetString(2)),
                Sql.Uuid(stored), Sql.Text(query.SiteId), Sql.Text(query.Locale), types);
            _rows = keyed.ToDictionary(r => r.Id);
            _children = keyed.OrderBy(r => r.Key, StringComparer.Ordinal).ThenBy(r => Sql.Id(r.Id), StringComparer.Ordinal).ToLookup(r => (r.Parent is null, r.Parent ?? Guid.Empty));
            _overridden = db.List("SELECT DISTINCT o.entry_id FROM main.overlay_documents o WHERE o.layer_id = $1 AND o.site_id = $2 AND o.locale = $3 ORDER BY 1",
                r => r.GetString(0), Sql.Uuid(stored), Sql.Text(query.SiteId), Sql.Text(query.Locale));
            return;
        }
        var pages = LayerPages(db, query);
        var touched = pages.Select(p => p.Entry).ToHashSet();
        var published = new Dictionary<Guid, (Guid? Parent, string Key)>();
        foreach (var entry in touched)
        {
            foreach (var place in db.List("SELECT parent_id, sort_key FROM placements WHERE entry_id = $1 AND site_id = $2", r => (r.GetUuid(0), r.GetString(1)),
                Sql.Uuid(entry), Sql.Text(query.SiteId)))
            {
                published[entry] = place;
            }
        }
        var placed = StackPlacements.Place(query.SiteId, published, pages, new Siblings(db, touched));
        var rows = db.List(
            """
            SELECT d.entry_id, d.head -> 'sys' ->> 'parent', d.visibility FROM stack_own_documents d
            WHERE d.site_id = $1 AND d.locale = $2 AND d.type IN (SELECT value FROM json_each($3))
            """,
            r =>
            {
                var (id, parent) = (r.GetGuid(0), r.GetUuid(1));
                // A row whose layers leave it placed elsewhere (which publishing wouldn't) goes after its siblings.
                return new Row(id, parent, placed.TryGetValue(id, out var place) && place.Parent == parent ? place.Key : "~" + id, r.GetString(2));
            }, Sql.Text(query.SiteId), Sql.Text(query.Locale), types);
        _rows = rows.ToDictionary(r => r.Id);
        _children = rows.OrderBy(r => r.Key, StringComparer.Ordinal).ThenBy(r => Sql.Id(r.Id), StringComparer.Ordinal).ToLookup(r => (r.Parent is null, r.Parent ?? Guid.Empty));
        _overridden = db.List(
            """
            SELECT DISTINCT x.entry_id FROM temp.stack_layers l CROSS JOIN draft_documents x ON x.layer_id = l.id AND coalesce(x.site_id, '') = $1
            WHERE x.locale = $2 ORDER BY 1
            """, r => r.GetString(0), Sql.Text(query.SiteId), Sql.Text(query.Locale));
    }

    public Row? Find(Guid id) => _rows.GetValueOrDefault(id);

    /// <summary>The stack's own pages under a parent (null for the top level), by sort key and id.</summary>
    public IReadOnlyList<Row> Children(Guid? parent) => [.. _children[(parent is null, parent ?? Guid.Empty)]];

    /// <summary>The stack's part of the tree's version.</summary>
    public string Version()
    {
        var text = new System.Text.StringBuilder();
        foreach (var row in _rows.Values.OrderBy(r => r.Id))
        {
            text.Append(row.Id).Append(' ').Append(row.Parent).Append(' ').Append(row.Key).Append(' ').Append(row.Visibility).Append('\n');
        }
        text.AppendJoin(',', _overridden);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString()))[..8]);
    }

    /// <summary>What each layer does to the places of the site's tree pages: its documents in any locale and its recorded changes.</summary>
    private static List<StackLayerPage> LayerPages(SqliteDb db, TreeQuery query)
    {
        var pages = new Dictionary<(int Layer, Guid Entry), StackLayerPage>();
        StackLayerPage Page(int layer, Guid entry) => pages.GetValueOrDefault((layer, entry)) ?? new StackLayerPage(entry, layer);
        var (site, types) = (Sql.Text(query.SiteId), Sql.TextArray(query.TreeTypes));
        foreach (var (layer, entry, kind, parent, key, order) in db.List(
            """
            SELECT l.n, c.entry_id, c.kind, c.payload ->> 'parent', c.payload ->> 'sortKey', c.payload ->> 'order'
            FROM temp.stack_layers l CROSS JOIN changes c ON c.changeset_id = l.id CROSS JOIN entries e ON e.id = c.entry_id
            WHERE e.site_id = $1 AND e.type IN (SELECT value FROM json_each($2)) AND (c.kind IN ('move', 'create') OR (c.kind IN ('unpublish', 'delete') AND c.locale IS NULL))
            """, r => (r.GetInt32(0), r.GetGuid(1), r.GetString(2), r.GetUuid(3), r.GetText(4), r.GetText(5)), site, types))
        {
            var page = Page(layer, entry);
            pages[(layer, entry)] = kind switch
            {
                "move" => page with { Moved = true, MoveParent = parent, MoveKey = key },
                "create" => page with { Created = (key ?? order) is not null, CreateParent = parent, CreateKey = key, CreateOrder = order },
                _ => page with { Removed = true },
            };
        }
        // The first locale's document names the parent; a page with tombstones only has none.
        foreach (var (layer, entry, tombstone, parent, key) in db.List(
            """
            SELECT l.n, x.entry_id, x.tombstone, x.head -> 'sys' ->> 'parent', (SELECT dp.sort_key FROM draft_places dp WHERE dp.entry_id = x.entry_id)
            FROM temp.stack_layers l CROSS JOIN draft_documents x ON x.layer_id = l.id AND coalesce(x.site_id, '') = $1
            WHERE x.type IN (SELECT value FROM json_each($2)) ORDER BY l.n, x.entry_id, x.locale
            """, r => (r.GetInt32(0), r.GetGuid(1), r.GetBoolean(2), r.GetUuid(3), r.GetText(4)), site, types))
        {
            var page = Page(layer, entry) with { DocumentKey = key };
            pages[(layer, entry)] = tombstone || page.HasDocument ? page : page with { HasDocument = true, DocumentParent = parent };
        }
        return [.. pages.Values];
    }

    /// <summary>The published siblings the stack doesn't touch, read as the placer asks.</summary>
    private sealed class Siblings(SqliteDb db, HashSet<Guid> touched) : ISiblingKeys
    {
        private const int Batch = 32;
        private readonly Dictionary<(string, Guid?), string?> _last = [];

        public string? Last(string siteId, Guid? parentId)
        {
            if (!_last.TryGetValue((siteId, parentId), out var last))
            {
                last = _last[(siteId, parentId)] = Read("<", "DESC", siteId, parentId, "￿", Guid.Empty).FirstOrDefault();
            }
            return last;
        }

        public (string? AtOrAfter, string? Next) From(string siteId, Guid? parentId, string key)
        {
            var keys = Read(">", "ASC", siteId, parentId, key, null).Take(2).ToList();
            return (keys.ElementAtOrDefault(0), keys.ElementAtOrDefault(1));
        }

        private IEnumerable<string> Read(string beyond, string order, string siteId, Guid? parentId, string key, Guid? id)
        {
            while (true)
            {
                var rows = db.List(
                    $"""
                    SELECT sort_key, entry_id FROM placements WHERE site_id = $1 AND parent_id IS $2 AND (sort_key, entry_id) {beyond} ($3, $4)
                    ORDER BY sort_key {order}, entry_id {order} LIMIT {Batch}
                    """, r => (Key: r.GetString(0), Id: r.GetGuid(1)), Sql.Text(siteId), Sql.Uuid(parentId), Sql.Text(key), Sql.Text(id is { } i ? Sql.Id(i) : ""));
                foreach (var row in rows.Where(r => !touched.Contains(r.Id)))
                {
                    yield return row.Key;
                }
                if (rows.Count < Batch)
                {
                    yield break;
                }
                (key, id) = (rows[^1].Key, rows[^1].Id);
            }
        }
    }
}
