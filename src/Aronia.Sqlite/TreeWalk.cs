using System.Globalization;
using Microsoft.Data.Sqlite;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>
/// A page of the tree, depth first: one index look-up per step. Postgres does the walk in one statement to save round
/// trips; here a step costs microseconds, so it is a loop. A page ends at the item limit, or when the walk has stepped over
/// more hidden pages than the budget allows (looking for a page's first child counts too), with the position to resume from.
/// A preview stack's own rows (<see cref="StackTree"/>) are merged with the published ones in order.
/// </summary>
internal sealed class TreeWalk(SqliteDb db, TreeQuery query)
{
    private sealed record Page(Guid Id, Guid? Parent, string Key, bool Seen);

    /// <summary>A place among siblings: after the page with this key and id (at first, before every sibling).</summary>
    private sealed class Place(string key, Guid id)
    {
        public string Key { get; set; } = key;

        public Guid Id { get; set; } = id;

        /// <summary>The next published sibling once it is read: it stays the next while the stack's own rows come before it.</summary>
        public Page? Published { get; set; }

        public bool IsRead { get; set; }

        public IReadOnlyList<StackTree.Row>? Own { get; set; }

        public int OwnIndex { get; set; }
    }

    private readonly StackTree? _stack = query.Source is StackSource ? new StackTree(db, query) : null;
    private readonly List<TreeItemRow> _items = [];
    private readonly List<Place> _path = [];
    private readonly HashSet<string>? _visibility = query.Visibility?.ToHashSet(StringComparer.Ordinal);
    private int _hidden;

    private SqliteParameter Seen => query.Visibility is null ? Sql.NullTextArray() : Sql.TextArray(query.Visibility);

    private static int Compare(string key, Guid id, string otherKey, Guid otherId) =>
        string.CompareOrdinal(key, otherKey) is var keys && keys != 0 ? keys : string.CompareOrdinal(Sql.Id(id), Sql.Id(otherId));

    private Page Map(StackTree.Row row) => new(row.Id, row.Parent, row.Key, _visibility is null || SqliteDb.Admits(row.Visibility, _visibility));

    private Page? One(string conditions, params SqliteParameter[] more) => db.List(
        $"""
        SELECT d.entry_id, d.parent_id, d.sort_key, $3 IS NULL OR visibility_admits(d.visibility, $3) FROM published_documents d
        WHERE d.site_id = $1 AND d.locale = $2 AND d.sort_key IS NOT NULL{(_stack is null ? "" : " AND " + PreviewStack.Untouched)} AND {conditions} LIMIT 1
        """,
        r => new Page(r.GetGuid(0), r.GetUuid(1), r.GetString(2), r.GetBoolean(3)), [Sql.Text(query.SiteId), Sql.Text(query.Locale), Seen, .. more]).FirstOrDefault();

    private Page? Find(Guid id) => _stack?.Find(id) is { } own ? Map(own) : One("d.entry_id = $4", Sql.Uuid(id));

    private Page? Root()
    {
        if (query.Root is { } id)
        {
            return Find(id);
        }
        var published = One("d.parent_id IS NULL AND ($3 IS NULL OR visibility_admits(d.visibility, $3)) ORDER BY d.sort_key, d.entry_id");
        var own = _stack?.Children(null).Select(Map).FirstOrDefault(p => p.Seen);
        return published is null || (own is not null && Compare(own.Key, own.Id, published.Key, published.Id) < 0) ? own : published;
    }

    /// <summary>
    /// Steps to a parent's next child, seen or hidden; null after the last. A stack can put a page under its own descendant (a
    /// changeset's move, then a publish under the moved page): a child already on the path is stepped over, so the walk never
    /// goes round the loop.
    /// </summary>
    private Page? Next(Guid parent, Place place)
    {
        var next = NextAny(parent, place);
        while (next is not null && _stack is not null && _path.Any(p => !ReferenceEquals(p, place) && p.Id == next.Id))
        {
            next = NextAny(parent, place);
        }
        return next;
    }

    private Page? NextAny(Guid parent, Place place)
    {
        if (!place.IsRead)
        {
            // Nothing comes before the empty id.
            place.Published = One("d.parent_id = $4 AND (d.sort_key, d.entry_id) > ($5, $6) ORDER BY d.sort_key, d.entry_id",
                Sql.Uuid(parent), Sql.Text(place.Key), Sql.Uuid(place.Id));
            place.IsRead = true;
        }
        if (_stack is not null && place.Own is null)
        {
            place.Own = _stack.Children(parent);
            while (place.OwnIndex < place.Own.Count && Compare(place.Own[place.OwnIndex].Key, place.Own[place.OwnIndex].Id, place.Key, place.Id) <= 0)
            {
                place.OwnIndex++;
            }
        }
        var next = place.Published;
        if (place.Own is { } rows && place.OwnIndex < rows.Count && (next is null || Compare(rows[place.OwnIndex].Key, rows[place.OwnIndex].Id, next.Key, next.Id) < 0))
        {
            next = Map(rows[place.OwnIndex++]);
        }
        else
        {
            place.IsRead = false;
        }
        if (next is not null)
        {
            (place.Key, place.Id) = (next.Key, next.Id);
        }
        return next;
    }

    public TreePage Read()
    {
        var next = Walk();
        var items = _items.ConvertAll(i => i with
        {
            Document = db.List(
                $"SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, {(query.Fields is null ? "d.doc" : Cut)} FROM {PreviewStack.Documents(query.Source)} d " +
                "WHERE d.entry_id = $1 AND d.site_id = $2 AND d.locale = $3",
                SqliteQueryStore.MapHit, [Sql.Uuid(i.EntryId), Sql.Text(query.SiteId), Sql.Text(query.Locale), .. query.Fields is { } fields ? [Sql.TextArray(fields)] : Array.Empty<SqliteParameter>()]).FirstOrDefault(),
        });
        var version = db.List("SELECT version FROM tree_versions WHERE site_id = $1 AND locale = $2", r => r.GetInt64(0), Sql.Text(query.SiteId), Sql.Text(query.Locale))
            .FirstOrDefault().ToString(CultureInfo.InvariantCulture);
        return new TreePage(items, next, _stack is null ? version : version + "." + _stack.Version());
    }

    /// <summary>
    /// The document with only the fields in <c>$4</c> whole (<see cref="TreeQuery.Fields"/>): every other field's value is
    /// <c>true</c> where it isn't null.
    /// </summary>
    private const string Cut = """
        CASE WHEN json_type(d.doc, '$.fields') = 'object' THEN json_patch(d.doc, json_object('fields', (
            SELECT json_group_object(f.key, json('true')) FROM json_each(d.doc, '$.fields') f
            WHERE f.type <> 'null' AND f.key NOT IN (SELECT value FROM json_each($4))))) ELSE d.doc END
        """;

    private TreePosition Position(Place? scan = null) =>
        new([.. _path.Select(p => p.Key)], [.. _path.Select(p => p.Id)], Inclusive: scan is not null, scan?.Key, scan?.Id);

    private TreePosition? Walk()
    {
        TreePosition? pending = null;
        if (query.After is { } after)
        {
            pending = Resume(after);
        }
        else if (Root() is { Seen: true } root)
        {
            _path.Add(new Place(root.Key, root.Id));
            pending = Add(root, new Place("", Guid.Empty));
        }
        // The root has no siblings: the walk ends when it has climbed back to it.
        while (pending is null && _path.Count > 1)
        {
            if (_items.Count >= query.Limit || _hidden > query.Budget)
            {
                return Position();
            }
            if (Next(_path[^2].Id, _path[^1]) is not { } page)
            {
                _path.RemoveAt(_path.Count - 1);
            }
            else if (page.Seen)
            {
                pending = Add(page, new Place("", Guid.Empty));
            }
            else
            {
                _hidden++;
            }
        }
        return pending;
    }

    /// <summary>
    /// Returns the page the path ends at, once it is known whether it has a child the reader sees, and goes on before that
    /// child when the children are wanted. Answers a position when the budget runs out first: the page is still to come.
    /// </summary>
    private TreePosition? Add(Page page, Place scan)
    {
        var depth = _path.Count - 1;
        while (true)
        {
            var before = new Place(scan.Key, scan.Id);
            var child = Next(page.Id, scan);
            if (child is { Seen: false })
            {
                if (++_hidden > query.Budget)
                {
                    return Position(scan);
                }
                continue;
            }
            _items.Add(new TreeItemRow(page.Id, page.Parent, depth, child is not null, null));
            if (child is not null && depth < query.Depth)
            {
                _path.Add(before);
            }
            return null;
        }
    }

    /// <summary>
    /// Takes up a position: every page above its last place must still be there, seen and under the parent the path has. At
    /// the first that isn't, the walk goes on after that page's place.
    /// </summary>
    private TreePosition? Resume(TreePosition after)
    {
        for (var i = 0; i < after.Ids.Count; i++)
        {
            _path.Add(new Place(after.Keys[i], after.Ids[i]));
            var last = i == after.Ids.Count - 1;
            if (last && !after.Inclusive)
            {
                break;
            }
            var page = Find(after.Ids[i]);
            if (page is not { Seen: true } || !(i == 0 ? query.Root is { } root ? page.Id == root : page.Parent is null : page.Parent == after.Ids[i - 1]))
            {
                break;
            }
            if (last)
            {
                return Add(page, new Place(after.ScanKey ?? "", after.ScanId ?? Guid.Empty));
            }
        }
        return null;
    }
}
