namespace Aronia.Postgres;

/// <summary>
/// The tree walk's statement (docs/spec/06-api.md#trees): one recursive CTE that reads runs of siblings in the locale's
/// tree index (<c>published_documents_tree</c>: site, locale, parent, sort key, id), each run up to the first page that
/// is live (visible to the reader) and has children, which it descends into on the next iteration; when a run ends it
/// climbs back to the deepest level that still has siblings after the path. A page is returned when its
/// <c>hasChildren</c> is known: a page with children is pending until its children's first run shows one the reader
/// sees (or that it has none). Pages hidden from the reader are stepped over and count against the work budget; pages
/// at the depth limit get an 8-child probe in the same run, and become the next step (a probe within the budget) when
/// that doesn't decide. A page of results ends at the item limit or when the budget runs out, with the position to
/// resume from (<see cref="Query.TreePosition"/>).
/// <para>
/// Cost: one iteration per page with children on the page, plus one per climb, plus one; each reads index ranges of at
/// most a window of rows (the items left plus some of the budget). Pages not live in the locale have no row in the
/// index, so they cost nothing. The planner fences (<c>OFFSET 0</c>, each window ordered and limited on its own, the
/// cut's explicit <c>ORDER BY</c>, the climb as a <c>LATERAL … LIMIT 1</c> in level order) each fixed a measured
/// regression in the spike: a subquery flattened and run per reference, a merge semi-join that reordered the cut, an
/// <c>EXISTS</c> made a semi-join that lost the deepest-first order. The statement is prepared, and JIT is off for it.
/// </para>
/// <para>
/// A preview stack (<see cref="Stack"/>) loads its layers' tree rows for the site and locale, resolved once per
/// request (entry, drafted parent, sort key as publishing the layers would place it, visibility), and the ids every
/// layer has a row of (documents or tombstones), into temporary tables of the read's transaction
/// (<see cref="LoadStackAsync"/>), indexed as the tree index is. Every read of a page's children merges the published
/// index range without those ids (a key look-up per row) with an index range of the stack's own rows, each side ordered
/// and limited on its own (a flat union got Append and Sort in the spike), so a page costs about what the page and
/// the stack's rows cost, not their product.
/// </para>
/// <para>
/// Resuming checks the position first: every page on its path (and a pending page) must still be live, visible and
/// under the parent the path has. At the first that isn't, the walk goes on after that page's place among its old
/// parent's children (its subtree is no longer there); when the root itself isn't, the walk ends.
/// </para>
/// </summary>
/// <remarks>
/// Parameters: <c>$1</c> site, <c>$2</c> locale, <c>$3</c> visibilities read (null for all), <c>$4</c> the root (null
/// for the site's), <c>$5</c> depth limit, <c>$6</c> item limit, <c>$7</c> budget, then the position (<c>$8</c> keys,
/// <c>$9</c> ids, <c>$10</c> inclusive, <c>$11</c> scan key, <c>$12</c> scan id; null keys and ids to start). A stack's
/// rows and the ids it overrides are in <c>pg_temp.tree_stack</c> and <c>pg_temp.tree_overridden</c>.
/// Rows: <c>kind</c> ('item' or 'next'), the iteration and position within it (the items' order), then an item's id,
/// parent, depth and hasChildren, or the next position.
/// </remarks>
internal static class TreeSql
{
    /// <summary>
    /// Loads a stack's tree rows and the ids it overrides into the transaction's temporary tables (dropped at its end),
    /// indexed for the walk: rows by (parent, sort key, id) and by id, overridden ids by id. They aren't analysed
    /// (statistics can't tell a parent with rows from one without, and the walk reads them in index order regardless).
    /// </summary>
    public static async ValueTask LoadStackAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        IReadOnlyCollection<(Guid Id, Guid? Parent, string SortKey, string Visibility)> rows, IReadOnlyCollection<Guid> overridden, CancellationToken ct)
    {
        await using var batch = new Npgsql.NpgsqlBatch(connection, transaction);
        void Add(string sql, params Npgsql.NpgsqlParameter[] parameters)
        {
            var command = new Npgsql.NpgsqlBatchCommand(sql);
            command.Parameters.AddRange(parameters);
            batch.BatchCommands.Add(command);
        }
        Add("""
            CREATE TEMP TABLE tree_stack (entry_id uuid NOT NULL, parent_id uuid NULL, sort_key text COLLATE "C" NOT NULL, visibility text NOT NULL) ON COMMIT DROP
            """);
        Add("INSERT INTO pg_temp.tree_stack SELECT * FROM unnest($1::uuid[], $2::uuid[], $3::text[], $4::text[])",
            Sql.UuidArray(rows.Select(r => r.Id)), Sql.NullableUuidArray(rows.Select(r => r.Parent)), Sql.TextArray(rows.Select(r => r.SortKey)),
            Sql.TextArray(rows.Select(r => r.Visibility)));
        Add("CREATE INDEX ON pg_temp.tree_stack (parent_id, sort_key, entry_id) INCLUDE (visibility)");
        Add("CREATE INDEX ON pg_temp.tree_stack (entry_id)");
        Add("CREATE TEMP TABLE tree_overridden (entry_id uuid PRIMARY KEY) ON COMMIT DROP");
        Add("INSERT INTO pg_temp.tree_overridden SELECT DISTINCT unnest($1::uuid[])", Sql.UuidArray(overridden));
        await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static string Published { get; } = Build(stack: false);

    public static string Stack { get; } = Build(stack: true);

    private const string Zero = "'00000000-0000-0000-0000-000000000000'::uuid";

    private static string Build(bool stack)
    {
        // The published rows of the locale's tree (minus the stack's ids).
        string Pub(string a) => $"{a}.site_id = $1 AND {a}.locale = $2 AND {a}.sort_key IS NOT NULL" +
            (stack ? $" AND NOT EXISTS (SELECT 1 FROM pg_temp.tree_overridden o_ WHERE o_.entry_id = {a}.entry_id)" : "");
        string Cols(string a) => $"{a}.entry_id, {a}.parent_id, {a}.sort_key, {a}.visibility";
        // Rows of the source matching conditions, in order and limited (tail), as a relation named a.
        // The stack's rows in index order: a parent's are a few of the table's, but its statistics can only say how many
        // a parent has on average, and an EXISTS or a LIMIT without an order was planned as a scan of the whole table, run
        // per row of the page (the published index is big enough that its reads are never planned so). An EXISTS drops
        // its ORDER BY, so the stack's side of one is a scalar subquery that keeps it.
        static string Ordered(string a, string tail) => tail.Contains("ORDER BY", StringComparison.Ordinal) ? tail : $"ORDER BY {a}.sort_key, {a}.entry_id {tail}";
        string Window(string a, string conditions, string tail) => stack
            ? $"(SELECT {a}.* FROM ((SELECT {Cols(a)} FROM published_documents {a} WHERE {Pub(a)} AND {conditions} {tail}) UNION ALL " +
              $"(SELECT {Cols(a)} FROM pg_temp.tree_stack {a} WHERE {conditions} {Ordered(a, tail)})) {a} {tail}) {a}"
            : $"(SELECT {Cols(a)} FROM published_documents {a} WHERE {Pub(a)} AND {conditions} {tail}) {a}";
        string Exists(string a, string conditions) => stack
            ? $"(EXISTS (SELECT 1 FROM published_documents {a} WHERE {Pub(a)} AND {conditions}) OR (SELECT 1 FROM pg_temp.tree_stack {a} WHERE {conditions} {Ordered(a, "LIMIT 1")}) IS NOT NULL)"
            : $"EXISTS (SELECT 1 FROM published_documents {a} WHERE {Pub(a)} AND {conditions})";
        static string Live(string a) => $"($3::text[] IS NULL OR {a}.visibility = ANY($3::text[]) OR visibility_admits({a}.visibility, $3::text[]))";
        // A stack can put a page under its own descendant (a changeset's move, then a publish under the moved page): a child that
        // is already on the path (levels 1 to upTo) is left out, so the walk never goes round the loop. The published tree has none.
        string OffPath(string a, string upTo) => stack ? $" AND NOT {a}.entry_id = ANY(w.i[1:{upTo}])" : "";
        var order = (string a) => $"ORDER BY {a}.sort_key, {a}.entry_id";
        // A page's first 8 children have one the reader sees.
        string Probe8(string parent) =>
            $"EXISTS (SELECT 1 FROM {Window("g", $"g.parent_id = {parent}", order("g") + " LIMIT 8")} WHERE {Live("g")})";
        var after = (string a) => $"{a}.sort_key >= t.pk AND (({a}.sort_key, {a}.entry_id) > (t.pk, t.pi) OR (t.pinc AND {a}.entry_id = t.pi))";
        var scanned = (string a) => $"({a}.sort_key, {a}.entry_id) > (coalesce(w.sk, ''), coalesce(w.si, {Zero}))";
        return $$"""
            WITH RECURSIVE
            -- Resuming: the first level of the position's path whose page isn't there any more (live, visible, under the
            -- path's parent; the last level only for a pending page, the others were returned).
            chk AS (
                SELECT (SELECT min(l.lvl) FROM generate_subscripts($9::uuid[], 1) AS l(lvl)
                        WHERE (l.lvl < cardinality($9::uuid[]) OR ($10 AND $12::uuid IS NOT NULL))
                          AND NOT {{Exists("x", $"x.entry_id = ($9::uuid[])[l.lvl] AND {Live("x")} AND CASE WHEN l.lvl = 1 THEN ($4::uuid IS NULL AND x.parent_id IS NULL) OR x.entry_id = $4::uuid ELSE x.parent_id = ($9::uuid[])[l.lvl - 1] END")}}) AS bad
                WHERE $9::uuid[] IS NOT NULL
            ),
            root AS (
                SELECT p.entry_id, p.parent_id, p.sort_key, {{Live("p")}} AS live, {{Exists("c", "c.parent_id = p.entry_id")}} AS haskids
                FROM {{Window("p", $"$9::uuid[] IS NULL AND (($4::uuid IS NULL AND p.parent_id IS NULL AND {Live("p")}) OR p.entry_id = $4::uuid)", order("p") + " LIMIT 1")}}
            ),
            walk AS (
                -- The start: a position (cut back to the last page still there), or the root (returned at once when it has
                -- no children; else pending).
                SELECT 0 AS it,
                       (CASE WHEN x.bad IS NULL THEN $8::text[] ELSE ($8::text[])[1:x.bad] END) COLLATE "C" AS k,
                       CASE WHEN x.bad IS NULL THEN $9::uuid[] ELSE ($9::uuid[])[1:x.bad] END AS i,
                       CASE WHEN x.bad = 1 THEN 'done' WHEN x.bad IS NOT NULL OR NOT $10 THEN 'next' WHEN $12::uuid IS NULL THEN 'nexti'
                            WHEN cardinality($9::uuid[]) - 1 >= $5 THEN 'probe' ELSE 'desc' END AS mode,
                       (CASE WHEN x.bad IS NULL THEN $11::text END) COLLATE "C" AS sk, CASE WHEN x.bad IS NULL THEN $12::uuid END AS si,
                       0::bigint AS lasth, 0::bigint AS emitted, 0::bigint AS hidden,
                       '{}'::uuid[] AS o_id, '{}'::uuid[] AS o_par, '{}'::int[] AS o_dep, '{}'::bool[] AS o_has,
                       NULL::text[] COLLATE "C" AS ck, NULL::uuid[] AS ci, NULL::bool AS cinc, NULL::text COLLATE "C" AS csk, NULL::uuid AS csi
                FROM chk x
                UNION ALL
                SELECT 0, ARRAY[r.sort_key] COLLATE "C", ARRAY[r.entry_id],
                       CASE WHEN NOT r.live THEN 'done' WHEN NOT r.haskids THEN 'next' WHEN $5 = 0 THEN 'probe' ELSE 'desc' END,
                       NULL, NULL, 0::bigint, CASE WHEN r.live AND NOT r.haskids THEN 1 ELSE 0 END::bigint, 0::bigint,
                       CASE WHEN r.live AND NOT r.haskids THEN ARRAY[r.entry_id] ELSE '{}' END, CASE WHEN r.live AND NOT r.haskids THEN ARRAY[r.parent_id] ELSE '{}' END,
                       CASE WHEN r.live AND NOT r.haskids THEN ARRAY[0] ELSE '{}' END, CASE WHEN r.live AND NOT r.haskids THEN ARRAY[false] ELSE '{}' END,
                       NULL, NULL, NULL, NULL, NULL
                FROM root r
                UNION ALL
                SELECT w.it + 1, s.k, s.i, s.mode, s.sk, s.si, s.lasth, w.emitted + s.n_emit, w.hidden + s.n_hid, s.o_id, s.o_par, s.o_dep, s.o_has, s.ck, s.ci, s.cinc, s.csk, s.csi
                FROM walk w
                CROSS JOIN LATERAL (
                    -- Where this iteration reads: tl, the path index of the rows read (their depth is tl - 1), under parent p,
                    -- after (pk, pi) (or at it, pinc); rp the items left, h the budget left, win the window.
                    SELECT t.*, cardinality(w.i) AS n, t.tl - 1 AS d,
                           $6 - w.emitted - CASE WHEN w.mode = 'desc' THEN 1 ELSE 0 END AS rp, $7 - w.hidden AS h,
                           greatest($6 - w.emitted - CASE WHEN w.mode = 'desc' THEN 1 ELSE 0 END, 1) + least($7 - w.hidden, 16 + 2 * w.lasth) + 1 AS win
                    FROM (
                        SELECT x.tl, w.i[x.tl - 1] AS p,
                               (CASE WHEN w.mode = 'desc' THEN coalesce(w.sk, '') ELSE w.k[x.tl] END) COLLATE "C" AS pk,
                               CASE WHEN w.mode = 'desc' THEN coalesce(w.si, {{Zero}}) ELSE w.i[x.tl] END AS pi,
                               w.mode = 'nexti' AND x.tl = cardinality(w.i) AS pinc
                        FROM (SELECT CASE WHEN w.mode IN ('desc', 'probe') THEN cardinality(w.i) + 1 ELSE (
                                -- The deepest level with siblings after the path: a nested loop in generate_series' order
                                -- (a LATERAL … LIMIT 1 isn't made a semi-join).
                                SELECT l.lvl FROM generate_series(cardinality(w.i), 2, -1) AS l(lvl)
                                CROSS JOIN LATERAL (SELECT 1 FROM {{Window("c", "c.parent_id = w.i[l.lvl - 1] AND c.sort_key >= w.k[l.lvl] AND ((c.sort_key, c.entry_id) > (w.k[l.lvl], w.i[l.lvl]) OR (w.mode = 'nexti' AND l.lvl = cardinality(w.i) AND c.entry_id = w.i[l.lvl]))" + OffPath("c", "l.lvl - 1"), "LIMIT 1")}}) e
                                LIMIT 1) END AS tl OFFSET 0) x
                        OFFSET 0
                    ) t
                    OFFSET 0
                ) t
                -- The cut: the window's first page the reader sees that has children and isn't decided by the 8-child probe.
                LEFT JOIN LATERAL (
                    SELECT c.sort_key, c.entry_id, c.visibility
                    FROM {{Window("c", "w.mode <> 'probe' AND c.parent_id = t.p AND " + after("c") + OffPath("c", "t.tl - 1"), order("c") + " LIMIT t.win")}}
                    WHERE {{Live("c")}}
                      AND {{Exists("g", "g.parent_id = c.entry_id")}}
                      AND (t.d < $5 OR (NOT {{Probe8("c.entry_id")}}
                           AND (SELECT count(*) FROM {{Window("g", "g.parent_id = c.entry_id", "LIMIT 9")}}) > 8))
                    -- The window's order (already sorted, so lazy): without it a merge semi-join may reorder.
                    ORDER BY c.sort_key, c.entry_id
                    LIMIT 1
                ) cut ON true
                -- The run: the window's rows before the cut, kept while the items fit the page and the steps the budget.
                LEFT JOIN LATERAL (
                    SELECT count(*) AS rows_total,
                           count(*) FILTER (WHERE r.kept AND r.live) AS n_live, count(*) FILTER (WHERE r.kept AND NOT r.live) AS n_hid,
                           bool_or(r.live) AS any_live,
                           coalesce(array_agg(r.entry_id ORDER BY r.sort_key, r.entry_id) FILTER (WHERE r.kept AND r.live), '{}') AS ids,
                           coalesce(array_agg(coalesce(r.probe, false) ORDER BY r.sort_key, r.entry_id) FILTER (WHERE r.kept AND r.live), '{}') AS has,
                           (array_agg(r.sort_key ORDER BY r.sort_key DESC, r.entry_id DESC) FILTER (WHERE r.kept))[1] AS last_k,
                           (array_agg(r.entry_id ORDER BY r.sort_key DESC, r.entry_id DESC) FILTER (WHERE r.kept))[1] AS last_i,
                           (array_agg(r.live ORDER BY r.sort_key, r.entry_id) FILTER (WHERE NOT r.kept))[1] AS cut_by_live
                    FROM (
                        SELECT r.*, (count(*) FILTER (WHERE r.live) OVER o) <= greatest(t.rp, 0) AND (count(*) FILTER (WHERE NOT r.live) OVER o) <= t.h AS kept
                        FROM (
                            SELECT c.sort_key, c.entry_id, {{Live("c")}} AS live,
                                   CASE WHEN t.d >= $5 THEN {{Probe8("c.entry_id")}} END AS probe
                            FROM {{Window("c", "w.mode <> 'probe' AND c.parent_id = t.p AND " + after("c") + OffPath("c", "t.tl - 1") + " AND (cut.entry_id IS NULL OR (c.sort_key, c.entry_id) < (cut.sort_key, cut.entry_id))", order("c") + " LIMIT t.win")}}
                            ORDER BY c.sort_key, c.entry_id
                        ) r
                        WINDOW o AS (ORDER BY r.sort_key, r.entry_id)
                    ) r
                ) run ON w.mode <> 'probe'
                -- The probe (a pending page at the depth limit): its first child the reader sees after the scan position,
                -- within the budget.
                LEFT JOIN LATERAL (
                    SELECT f.sort_key AS f_k, f.entry_id AS f_i,
                           CASE WHEN f.entry_id IS NOT NULL THEN (SELECT count(*) FROM {{Window("c", $"c.parent_id = w.i[t.n] AND {scanned("c")} AND (c.sort_key, c.entry_id) < (f.sort_key, f.entry_id)", "")}}) END AS before_f,
                           CASE WHEN f.entry_id IS NULL THEN (SELECT array[count(*)::text, max(x.sort_key || ' ' || x.entry_id::text)]
                                FROM {{Window("x", $"x.parent_id = w.i[t.n] AND {scanned("x")}", order("x") + " LIMIT t.h")}}) END AS win
                    FROM (SELECT 1) one LEFT JOIN LATERAL (
                        SELECT c.sort_key, c.entry_id, c.visibility
                        FROM {{Window("c", $"c.parent_id = w.i[t.n] AND {scanned("c")}", order("c") + " LIMIT t.h")}}
                        WHERE {{Live("c")}}
                        ORDER BY c.sort_key, c.entry_id
                        LIMIT 1) f ON true
                    WHERE w.mode = 'probe'
                ) pr ON true
                -- The next state.
                CROSS JOIN LATERAL (
                    SELECT
                        -- A pending page's hasChildren (desc): true, false, or null when the budget ran out first.
                        CASE WHEN w.mode <> 'desc' THEN NULL WHEN run.any_live OR cut.entry_id IS NOT NULL THEN true
                             WHEN run.cut_by_live IS NULL AND run.rows_total < t.win THEN false END AS xres,
                        w.emitted + coalesce(run.n_live, 0) AS emitted_run
                    OFFSET 0
                ) x
                CROSS JOIN LATERAL (
                    SELECT
                        CASE WHEN w.mode = 'probe' THEN (CASE WHEN pr.f_i IS NOT NULL OR (pr.win[1])::int < t.h THEN 1 ELSE 0 END)
                             ELSE coalesce(run.n_live, 0) + CASE WHEN x.xres IS NOT NULL THEN 1 ELSE 0 END END AS n_emit,
                        CASE WHEN w.mode = 'probe' THEN coalesce(pr.before_f, least((pr.win[1])::int, t.h)) ELSE coalesce(run.n_hid, 0) END AS n_hid,
                        CASE WHEN w.mode = 'probe' THEN CASE WHEN (pr.f_i IS NOT NULL OR (pr.win[1])::int < t.h) THEN ARRAY[w.i[t.n]] ELSE '{}' END
                             WHEN x.xres IS NOT NULL THEN w.i[t.n] || run.ids ELSE run.ids END AS o_id,
                        CASE WHEN w.mode = 'probe' THEN CASE WHEN (pr.f_i IS NOT NULL OR (pr.win[1])::int < t.h) THEN ARRAY[w.i[t.n - 1]] ELSE '{}' END
                             WHEN x.xres IS NOT NULL THEN w.i[t.n - 1] || array_fill(t.p, ARRAY[cardinality(run.ids)]) ELSE array_fill(t.p, ARRAY[cardinality(run.ids)]) END AS o_par,
                        CASE WHEN w.mode = 'probe' THEN CASE WHEN (pr.f_i IS NOT NULL OR (pr.win[1])::int < t.h) THEN ARRAY[t.n - 1] ELSE '{}' END
                             WHEN x.xres IS NOT NULL THEN (t.n - 1) || array_fill(t.d, ARRAY[cardinality(run.ids)]) ELSE array_fill(t.d, ARRAY[cardinality(run.ids)]) END AS o_dep,
                        CASE WHEN w.mode = 'probe' THEN CASE WHEN (pr.f_i IS NOT NULL OR (pr.win[1])::int < t.h) THEN ARRAY[pr.f_i IS NOT NULL] ELSE '{}' END
                             WHEN x.xres IS NOT NULL THEN x.xres || run.has ELSE run.has END AS o_has,
                        st.*
                    FROM (SELECT
                        -- What comes next: stop (with a position), descend into or probe the cut, or go on after the run.
                        CASE
                            WHEN w.mode = 'probe' AND pr.f_i IS NULL AND (pr.win[1])::int >= t.h THEN 'budget'
                            WHEN w.mode = 'probe' THEN 'next'
                            WHEN t.tl IS NULL THEN 'end'
                            WHEN run.cut_by_live THEN 'limit'
                            WHEN NOT run.cut_by_live THEN CASE WHEN w.mode = 'desc' AND x.xres IS NULL THEN 'budget-pending' ELSE 'budget' END
                            WHEN x.emitted_run + CASE WHEN x.xres IS NOT NULL THEN 1 ELSE 0 END >= $6 THEN 'limit'
                            WHEN cut.entry_id IS NOT NULL THEN CASE WHEN t.d >= $5 THEN 'probe' ELSE 'desc' END
                            WHEN w.mode = 'desc' AND x.xres IS NULL THEN 'rescan'
                            ELSE 'next'
                        END AS what OFFSET 0) st0
                    CROSS JOIN LATERAL (SELECT
                        CASE WHEN st0.what IN ('next', 'desc', 'probe') THEN st0.what WHEN st0.what = 'rescan' THEN 'desc' ELSE 'done' END AS mode,
                        CASE WHEN st0.what IN ('desc', 'probe') AND w.mode <> 'probe' THEN w.k[1:t.tl - 1] || cut.sort_key
                             WHEN st0.what = 'next' AND w.mode <> 'probe' AND run.last_i IS NOT NULL THEN w.k[1:t.tl - 1] || run.last_k
                             ELSE w.k END AS k,
                        CASE WHEN st0.what IN ('desc', 'probe') AND w.mode <> 'probe' THEN w.i[1:t.tl - 1] || cut.entry_id
                             WHEN st0.what = 'next' AND w.mode <> 'probe' AND run.last_i IS NOT NULL THEN w.i[1:t.tl - 1] || run.last_i
                             ELSE w.i END AS i,
                        (CASE WHEN st0.what = 'rescan' THEN run.last_k END) COLLATE "C" AS sk, CASE WHEN st0.what = 'rescan' THEN run.last_i END AS si,
                        coalesce(run.n_hid, 0) AS lasth,
                        -- The position to resume from.
                        CASE WHEN st0.what = 'budget' AND w.mode = 'probe' THEN w.k
                             WHEN st0.what = 'budget-pending' THEN w.k
                             WHEN st0.what IN ('limit', 'budget') THEN w.k[1:t.tl - 1] || coalesce(run.last_k, t.pk) END AS ck,
                        CASE WHEN st0.what = 'budget' AND w.mode = 'probe' THEN w.i
                             WHEN st0.what = 'budget-pending' THEN w.i
                             WHEN st0.what IN ('limit', 'budget') THEN w.i[1:t.tl - 1] || coalesce(run.last_i, t.pi) END AS ci,
                        CASE WHEN st0.what = 'budget' AND w.mode = 'probe' THEN true WHEN st0.what = 'budget-pending' THEN true
                             WHEN st0.what IN ('limit', 'budget') THEN run.last_i IS NULL AND t.pinc END AS cinc,
                        (CASE WHEN st0.what = 'budget' AND w.mode = 'probe' THEN split_part(pr.win[2], ' ', 1)
                              WHEN st0.what = 'budget-pending' THEN coalesce(run.last_k, w.sk) END) COLLATE "C" AS csk,
                        CASE WHEN st0.what = 'budget' AND w.mode = 'probe' THEN split_part(pr.win[2], ' ', 2)::uuid
                             WHEN st0.what = 'budget-pending' THEN coalesce(run.last_i, w.si) END AS csi
                    ) st
                ) s
                WHERE w.mode <> 'done'
            )
            SELECT 'item'::text AS kind, w.it, u.n, u.id, u.par, u.dep, u.has, NULL::text[] AS keys, NULL::uuid[] AS ids, NULL::bool AS incl, NULL::text AS scan_key, NULL::uuid AS scan_id
            FROM walk w CROSS JOIN LATERAL unnest(w.o_id, w.o_par, w.o_dep, w.o_has) WITH ORDINALITY AS u(id, par, dep, has, n)
            UNION ALL
            SELECT 'next', w.it, 0, NULL, NULL, NULL, NULL, w.ck, w.ci, w.cinc, w.csk, w.csi FROM walk w WHERE w.ci IS NOT NULL
            """;
    }
}
