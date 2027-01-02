namespace Aronia.Sqlite;

/// <summary>
/// What the planner should expect of a site: rows, then how many share each prefix of an index's columns. Without it SQLite
/// takes a site or a locale for something few rows share, and reads a whole site where an entry's own index has one row. The
/// numbers are written here rather than measured (<c>ANALYZE</c>), so a new database, a test's and a large one get the same plans.
/// They are this version's, not the file's: startup writes them again when they differ, after an upgrade or someone's <c>ANALYZE</c>.
/// </summary>
internal static class Statistics
{
    private static readonly Dictionary<string, (string Table, string Numbers)> System = new(StringComparer.Ordinal)
    {
        ["api_tokens_creator"] = ("api_tokens", "1000 100"),
        ["changes_entry"] = ("changes", "2000 2"),
        ["changes_key"] = ("changes", "2000 50 2 1 1"),
        ["changes_parent"] = ("changes", "1000 40 5 1"),
        ["comment_replies_comment"] = ("comment_replies", "4000 3 1 1"),
        ["sqlite_autoindex_comment_replies_1"] = ("comment_replies", "4000 1"),
        ["comments_entry"] = ("comments", "4000 4 1 1"),
        ["comments_fixed_in"] = ("comments", "1000 10 3 1 1"),
        ["comments_open_entry"] = ("comments", "500 3 1 1"),
        ["comments_open_site"] = ("comments", "500 250 3 1 1"),
        ["sqlite_autoindex_comments_1"] = ("comments", "4000 1"),
        ["draft_documents_entry"] = ("draft_documents", "1000 2"),
        ["draft_documents_key"] = ("draft_documents", "1000 100 90 2 1"),
        ["draft_documents_layer_entry"] = ("draft_documents", "1000 100 2"),
        ["draft_documents_parent"] = ("draft_documents", "1000 5"),
        // A layer that renames a page or a mount has a route for every page below it.
        ["draft_routes_derived"] = ("draft_routes", "2000 500 200"),
        ["draft_routes_entry"] = ("draft_routes", "2500 2"),
        ["draft_routes_mount"] = ("draft_routes", "20 2 2 1 1"),
        ["draft_routes_path"] = ("draft_routes", "2500 600 600 300 1"),
        ["draft_search_documents_entry"] = ("draft_search_documents", "1000 2"),
        ["draft_search_documents_key"] = ("draft_search_documents", "1000 100 90 2 1"),
        ["draft_search_documents_titleless"] = ("draft_search_documents", "1000 2"),
        ["drafts_changeset"] = ("drafts", "500 20"),
        ["drafts_part_changeset"] = ("drafts", "1000 2 2 1"),
        ["entries_created"] = ("entries", "20000 1 1"),
        ["entries_created_in"] = ("entries", "200 20"),
        ["entries_singleton"] = ("entries", "20 4 1 1"),
        ["entries_type"] = ("entries", "20000 2000"),
        ["sqlite_autoindex_entries_1"] = ("entries", "20000 1"),
        ["entry_find_keys_any_edited"] = ("entry_find_keys", "20000 2000 1900 1800 900 1 1"),
        ["entry_find_keys_any_title"] = ("entry_find_keys", "20000 2000 1900 1800 900 2 1"),
        ["entry_find_keys_edited"] = ("entry_find_keys", "60000 6000 5700 5400 1800 1 1"),
        ["entry_find_keys_editor"] = ("entry_find_keys", "30000 3000 2900 2800 1 1"),
        ["entry_find_keys_status_edited"] = ("entry_find_keys", "60000 6000 5700 5400 1800 900 1 1"),
        ["entry_find_keys_status_title"] = ("entry_find_keys", "60000 6000 5700 5400 1800 900 2 1"),
        ["entry_find_keys_title"] = ("entry_find_keys", "60000 6000 5700 5400 1800 2 1"),
        ["entry_find_keys_tree"] = ("entry_find_keys", "20000 10000 20 1 1"),
        ["entry_find_keys_view_edited"] = ("entry_find_keys", "20000 19000 10000 1 1 1"),
        ["events_actor"] = ("events", "200000 20000"),
        ["events_changeset"] = ("events", "60000 60 1"),
        ["events_client"] = ("events", "60000 6000 1"),
        ["events_entry"] = ("events", "200000 10 1"),
        ["events_payload_from"] = ("events", "1000 10"),
        ["events_payload_owner"] = ("events", "1000 10"),
        ["events_tx_position"] = ("events", "200000 5 1"),
        ["events_user"] = ("events", "1000 10"),
        ["job_runs_job"] = ("job_runs", "10000 1000 1"),
        ["job_runs_queued"] = ("job_runs", "20 2"),
        ["job_runs_running"] = ("job_runs", "4 1"),
        ["job_runs_waiting_key"] = ("job_runs", "10 5 1"),
        ["sqlite_autoindex_job_runs_1"] = ("job_runs", "10000 1"),
        ["parts_publish_until"] = ("parts", "20000 100"),
        ["placements_siblings"] = ("placements", "20000 10000 20 1 1"),
        ["placements_tree_path"] = ("placements", "20000 1"),
        ["sqlite_autoindex_placements_1"] = ("placements", "20000 1"),
        ["published_documents_entry"] = ("published_documents", "20000 2"),
        ["published_documents_key"] = ("published_documents", "20000 10000 2 1"),
        ["published_documents_listing"] = ("published_documents", "20000 10000 2000 1000 2 1"),
        ["published_documents_parent"] = ("published_documents", "20000 10000 5000 20 2 1"),
        ["published_documents_tree"] = ("published_documents", "20000 10000 5000 20 1 1 1"),
        ["published_documents_title"] = ("published_documents", "20000 10000 2000 1000 2 1"),
        ["reference_index_from_draft"] = ("reference_index", "5000 3 2 1"),
        ["reference_index_from_latest"] = ("reference_index", "40000 3"),
        ["reference_index_from_published"] = ("reference_index", "40000 3"),
        ["reference_index_from_version"] = ("reference_index", "100000 3"),
        ["reference_index_to"] = ("reference_index", "100000 20"),
        ["reference_index_to_page"] = ("reference_index", "45000 10 2 2 2 1 1 1"),
        ["reference_index_to_published"] = ("reference_index", "40000 10"),
        // Version overlays (M24-B): a few per published changeset compared, each with the documents of that changeset's entries.
        ["overlay_documents_key"] = ("overlay_documents", "5000 500 1 1 1"),
        ["sqlite_autoindex_overlay_routes_1"] = ("overlay_routes", "2000 200 1 1 1"),
        ["overlay_routes_path"] = ("overlay_routes", "2000 200 200 100 1"),
        ["sqlite_autoindex_version_overlays_1"] = ("version_overlays", "100 1"),
        ["version_overlays_changeset"] = ("version_overlays", "100 2"),
        ["recovery_requests_user_kind"] = ("recovery_requests", "100 10 1"),
        ["routes_anchor"] = ("routes", "100 50 25 5 1"),
        ["routes_anchor_entry"] = ("routes", "100 2"),
        ["routes_anchor_lookup"] = ("routes", "100 50 25 1"),
        ["routes_anchored"] = ("routes", "5000 50 1"),
        ["routes_canonical_entry"] = ("routes", "20000 10000 5000 1"),
        ["routes_entry"] = ("routes", "25000 2"),
        ["routes_full_path"] = ("routes", "20000 10000 5000 1"),
        ["routes_mount"] = ("routes", "20 10 5 1"),
        ["routes_path_prefix"] = ("routes", "25000 12000 6000 2"),
        ["routes_prefix_redirect"] = ("routes", "100 50 25 1"),
        ["routes_redirect"] = ("routes", "2000 1000 500 1"),
        ["routes_source"] = ("routes", "200 2"),
        ["sqlite_autoindex_routes_1"] = ("routes", "25000 1"),
        ["runs_actor"] = ("runs", "1000 50 1"),
        ["runs_pending"] = ("runs", "10 1"),
        ["sqlite_autoindex_runs_1"] = ("runs", "1000 1"),
        ["search_documents_entry"] = ("search_documents", "20000 2"),
        ["search_documents_key"] = ("search_documents", "20000 10000 2 1"),
        ["search_documents_newest"] = ("search_documents", "20000 10000 2 1 1"),
        ["search_documents_titleless"] = ("search_documents", "20000 2"),
        ["search_documents_wordless"] = ("search_documents", "10000 10000"),
        // The forms package's submissions, made by it at startup (SqliteFormsStore): kept for a few weeks.
        ["forms_submissions_form"] = ("forms_submissions", "5000 50 5 1 1"),
        ["forms_submissions_delete"] = ("forms_submissions", "5000 1"),
        ["forms_submissions_handled_by"] = ("forms_submissions", "5000 500"),
        // The statistics module's (docs/spec/10-platform.md#statistics), made by it at startup (SqliteStatisticsStore): a few hundred pages a day.
        ["statistics_bot_pages_entry"] = ("statistics_bot_pages", "50000 100 5"),
        ["statistics_search_clicks_entry"] = ("statistics_search_clicks", "50000 100 5"),
        ["statistics_views_entry"] = ("statistics_views", "200000 400 2"),
        ["versions_changeset"] = ("versions", "10000 50"),
        ["versions_checkpoints_created"] = ("versions", "50000 2"),
        ["versions_entry_history"] = ("versions", "200000 10 1 1 1"),
        ["versions_files"] = ("versions", "5000 5"),
        ["versions_layer_checkpoints"] = ("versions", "50000 5 3 2 1"),
        ["versions_published_changeset"] = ("versions", "5000 5"),
        ["sqlite_autoindex_webhook_deliveries_1"] = ("webhook_deliveries", "20000 1"),
        ["webhook_deliveries_created"] = ("webhook_deliveries", "20000 2"),
        ["webhook_deliveries_due"] = ("webhook_deliveries", "50 2"),
        ["webhook_deliveries_message"] = ("webhook_deliveries", "20000 5000 1"),
        ["webhook_deliveries_webhook"] = ("webhook_deliveries", "20000 5000 1"),
    };

    /// <summary>Of a field's index (<c>aronia_f_…</c> or <c>aronia_s_…</c>): a scalar's goes on with the value, the entry and who may see it (a key's with the key); a list's stops at the locale.</summary>
    public static string OfField(bool scalar) => scalar ? "2000 2000 1000 5 1 1" : "2000 2000 1000";

    /// <summary>Of an index a module makes at startup.</summary>
    public static string Of(string index) => System[index].Numbers;

    /// <summary>Writes the numbers of every index the file has, unless it has them already.</summary>
    public static void Refresh(SqliteDb db)
    {
        var expected = db.List(
            """
            SELECT s.name, s.tbl_name, (SELECT count(*) FROM pragma_index_info(s.name)) FROM sqlite_schema s WHERE s.type = 'index'
            """, r => (Index: r.GetString(0), Table: r.GetString(1), Columns: r.GetInt32(2)))
            .Select(i => (i.Table, i.Index, Numbers: System.TryGetValue(i.Index, out var known) ? known.Numbers
                : i.Index.StartsWith("aronia_f_", StringComparison.Ordinal) || i.Index.StartsWith("aronia_s_", StringComparison.Ordinal) ? OfField(i.Columns > 2) : null))
            .Where(i => i.Numbers is not null).ToHashSet();
        // Makes the table where there is none, and nothing else.
        db.Run("ANALYZE sqlite_schema");
        if (expected.SetEquals(db.List("SELECT tbl, idx, stat FROM sqlite_stat1", r => (r.GetString(0), r.GetText(1) ?? "", (string?)r.GetString(2)))))
        {
            return;
        }
        db.Run("BEGIN IMMEDIATE");
        try
        {
            db.Run("DELETE FROM sqlite_stat1");
            foreach (var (table, index, numbers) in expected)
            {
                db.Execute("INSERT INTO sqlite_stat1 (tbl, idx, stat) VALUES ($1, $2, $3)", Sql.Text(table), Sql.Text(index), Sql.Text(numbers));
            }
            // Read by the connections there are; those opened later read them anyway.
            db.Run("ANALYZE sqlite_schema");
            db.Run("COMMIT");
        }
        catch
        {
            db.RollBack();
            throw;
        }
    }

    /// <summary>Writes the numbers of one new index, in its transaction.</summary>
    public static void Add(SqliteDb db, string table, string index, string numbers)
    {
        db.Execute("DELETE FROM sqlite_stat1 WHERE idx = $1", Sql.Text(index));
        db.Execute("INSERT INTO sqlite_stat1 (tbl, idx, stat) VALUES ($1, $2, $3)", Sql.Text(table), Sql.Text(index), Sql.Text(numbers));
        db.Run("ANALYZE sqlite_schema");
    }
}
