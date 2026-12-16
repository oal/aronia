using System.Globalization;
using Microsoft.Data.Sqlite;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>
/// A page of the published tree, depth first: one index look-up per step. Postgres does the walk in one statement to save
/// round trips; here a step costs microseconds, so it is a loop. A page ends at the item limit, or when the walk has
/// stepped over more hidden pages than the budget allows, with the path to resume from.
/// </summary>
internal sealed class TreeWalk(SqliteDb db, TreeQuery query)
{
    private sealed record Page(Guid Id, Guid? Parent, string Key, bool Seen);

    private const string Columns = "d.entry_id, d.parent_id, d.sort_key, $3 IS NULL OR visibility_admits(d.visibility, $3)";

    private readonly List<TreeItemRow> _items = [];
    private readonly List<(string Key, Guid Id)> _path = [];

    private SqliteParameter Seen => query.Visibility is null ? Sql.NullTextArray() : Sql.TextArray(query.Visibility);

    private static Page Map(SqliteDataReader r) => new(r.GetGuid(0), r.GetUuid(1), r.GetString(2), r.GetBoolean(3));

    private Page? One(string conditions, params SqliteParameter[] more) => db.List(
        $"SELECT {Columns} FROM published_documents d WHERE d.site_id = $1 AND d.locale = $2 AND d.sort_key IS NOT NULL AND {conditions} LIMIT 1",
        Map, [Sql.Text(query.SiteId), Sql.Text(query.Locale), Seen, .. more]).FirstOrDefault();

    private Page? Find(Guid id) => One("d.entry_id = $4", Sql.Uuid(id));

    private Page? Root() => query.Root is { } id ? Find(id)
        : One("d.parent_id IS NULL AND ($3 IS NULL OR visibility_admits(d.visibility, $3)) ORDER BY d.sort_key, d.entry_id");

    private Page? NextChild(Guid parent, (string Key, Guid Id) after) =>
        One("d.parent_id = $4 AND (d.sort_key, d.entry_id) > ($5, $6) ORDER BY d.sort_key, d.entry_id", Sql.Uuid(parent), Sql.Text(after.Key), Sql.Uuid(after.Id));

    private bool HasChildren(Guid id) =>
        One("d.parent_id = $4 AND ($3 IS NULL OR visibility_admits(d.visibility, $3))", Sql.Uuid(id)) is not null;

    public TreePage Read()
    {
        var next = Walk();
        var items = _items.ConvertAll(i => i with
        {
            Document = db.List("SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, d.doc FROM published_documents d WHERE d.entry_id = $1 AND d.site_id = $2 AND d.locale = $3",
                r => new DocumentHit(r.GetGuid(0), r.GetText(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5)),
                Sql.Uuid(i.EntryId), Sql.Text(query.SiteId), Sql.Text(query.Locale)).FirstOrDefault(),
        });
        var version = db.List("SELECT version FROM tree_versions WHERE site_id = $1 AND locale = $2", r => r.GetInt64(0), Sql.Text(query.SiteId), Sql.Text(query.Locale));
        return new TreePage(items, next, version.FirstOrDefault().ToString(CultureInfo.InvariantCulture));
    }

    private TreePosition? Walk()
    {
        if (query.After is null)
        {
            if (Root() is not { Seen: true } root)
            {
                return null;
            }
            Add(root);
        }
        else if (!Resume(query.After))
        {
            return null;
        }
        var hidden = 0;
        // The root has no siblings: the walk ends when it has climbed back to it.
        while (_path.Count > 1)
        {
            if (_items.Count >= query.Limit || hidden > query.Budget)
            {
                return new TreePosition([.. _path.Select(p => p.Key)], [.. _path.Select(p => p.Id)], Inclusive: false, null, null);
            }
            var last = _path[^1];
            _path.RemoveAt(_path.Count - 1);
            if (NextChild(_path[^1].Id, last) is not { } page)
            {
                continue;
            }
            if (page.Seen)
            {
                Add(page);
            }
            else
            {
                hidden++;
                _path.Add((page.Key, page.Id));
            }
        }
        return null;
    }

    /// <summary>Returns a page, and goes on before its first child when its children are wanted.</summary>
    private void Add(Page page)
    {
        var depth = _path.Count;
        var parents = HasChildren(page.Id);
        _path.Add((page.Key, page.Id));
        _items.Add(new TreeItemRow(page.Id, page.Parent, depth, parents, null));
        if (parents && depth < query.Depth)
        {
            _path.Add(("", Guid.Empty));
        }
    }

    /// <summary>
    /// Takes up a position: every page above its last place must still be there, seen and under the parent the path has. At
    /// the first that isn't, the walk goes on after that page's place.
    /// </summary>
    private bool Resume(TreePosition after)
    {
        for (var i = 0; i < after.Ids.Count; i++)
        {
            _path.Add((after.Keys[i], after.Ids[i]));
            if (i == after.Ids.Count - 1)
            {
                break;
            }
            var page = Find(after.Ids[i]);
            var there = page is { Seen: true } && (i == 0 ? query.Root is { } root ? page.Id == root : page.Parent is null : page.Parent == after.Ids[i - 1]);
            if (!there)
            {
                break;
            }
        }
        return _path.Count > 1;
    }
}
