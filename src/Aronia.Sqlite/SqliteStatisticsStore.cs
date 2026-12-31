using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>
/// The statistics module's totals on SQLite (docs/spec/10-platform.md#statistics): the same tables and answers as
/// <c>PostgresStatisticsStore</c>, which a change here is a change to too. A day is text, <c>yyyy-MM-dd</c>, so it compares as a day.
/// </summary>
internal sealed class SqliteStatisticsStore(SqliteSession session) : SqliteStoreBase(session), IStatisticsStore
{
    private static readonly string[] Tables =
    [
        """
        CREATE TABLE IF NOT EXISTS statistics_views (
            site_id TEXT NOT NULL, day TEXT NOT NULL, locale TEXT NOT NULL, entry_id TEXT NOT NULL,
            views INTEGER NOT NULL DEFAULT 0, entrances INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (site_id, day, locale, entry_id)
        ) STRICT, WITHOUT ROWID
        """,
        """
        CREATE TABLE IF NOT EXISTS statistics_referrers (
            site_id TEXT NOT NULL, day TEXT NOT NULL, host TEXT NOT NULL,
            entrances INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (site_id, day, host)
        ) STRICT, WITHOUT ROWID
        """,
        """
        CREATE TABLE IF NOT EXISTS statistics_searches (
            site_id TEXT NOT NULL, day TEXT NOT NULL, locale TEXT NOT NULL, term TEXT NOT NULL,
            searches INTEGER NOT NULL DEFAULT 0, without_results INTEGER NOT NULL DEFAULT 0, clicks INTEGER NOT NULL DEFAULT 0, results INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (site_id, day, locale, term)
        ) STRICT, WITHOUT ROWID
        """,
        """
        CREATE TABLE IF NOT EXISTS statistics_search_clicks (
            site_id TEXT NOT NULL, day TEXT NOT NULL, locale TEXT NOT NULL, term TEXT NOT NULL, entry_id TEXT NOT NULL,
            clicks INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (site_id, day, locale, term, entry_id)
        ) STRICT, WITHOUT ROWID
        """,
        """
        CREATE TABLE IF NOT EXISTS statistics_missing (
            site_id TEXT NOT NULL, day TEXT NOT NULL, locale TEXT NOT NULL, path TEXT NOT NULL, bot TEXT NOT NULL,
            requests INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (site_id, day, locale, path, bot)
        ) STRICT, WITHOUT ROWID
        """,
        """
        CREATE TABLE IF NOT EXISTS statistics_bots (
            site_id TEXT NOT NULL, day TEXT NOT NULL, bot TEXT NOT NULL,
            fetches INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (site_id, day, bot)
        ) STRICT, WITHOUT ROWID
        """,
        """
        CREATE TABLE IF NOT EXISTS statistics_bot_pages (
            site_id TEXT NOT NULL, day TEXT NOT NULL, locale TEXT NOT NULL, entry_id TEXT NOT NULL, bot TEXT NOT NULL,
            fetches INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (site_id, day, locale, entry_id, bot)
        ) STRICT, WITHOUT ROWID
        """,
        """
        CREATE TABLE IF NOT EXISTS statistics_bot_latest (
            site_id TEXT NOT NULL, locale TEXT NOT NULL, entry_id TEXT NOT NULL, bot TEXT NOT NULL,
            last_fetched TEXT NOT NULL,
            PRIMARY KEY (site_id, locale, entry_id, bot)
        ) STRICT, WITHOUT ROWID
        """,
        """
        CREATE TABLE IF NOT EXISTS statistics_dismissals (
            site_id TEXT NOT NULL, finding TEXT NOT NULL,
            count INTEGER NOT NULL DEFAULT 0, dismissed_at TEXT NOT NULL, dismissed_by TEXT NOT NULL,
            PRIMARY KEY (site_id, finding)
        ) STRICT, WITHOUT ROWID
        """,
    ];

    private static readonly string[] ByEntry = ["statistics_views", "statistics_search_clicks", "statistics_bot_pages"];

    public async ValueTask EnsureAsync(CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        Session.Write(db =>
        {
            foreach (var table in Tables)
            {
                db.Run(table);
            }
            var there = db.List("SELECT name FROM sqlite_schema WHERE type = 'index'", r => r.GetString(0)).ToHashSet();
            foreach (var table in ByEntry.Where(t => !there.Contains(t + "_entry")))
            {
                db.Run($"CREATE INDEX {table}_entry ON {table} (entry_id, day)");
                Statistics.Add(db, table, table + "_entry", Statistics.Of(table + "_entry"));
            }
            return true;
        });
        Session.Wrote = true;
    }

    public async ValueTask<IReadOnlySet<StatisticsPage>> GetPublishedAsync(IReadOnlyCollection<StatisticsPage> pages, CancellationToken ct) =>
        pages.Count == 0 ? new HashSet<StatisticsPage>() : (await ListAsync(
            """
            SELECT k.value ->> 0, k.value ->> 1, k.value ->> 2 FROM json_each($1) k
            WHERE EXISTS (SELECT 1 FROM published_documents d WHERE d.entry_id = k.value ->> 2 AND d.locale = k.value ->> 1 AND (d.site_id = k.value ->> 0 OR d.site_id IS NULL))
            """,
            r => new StatisticsPage(r.GetString(0), r.GetString(1), r.GetGuid(2)), ct, Rows(pages, p => new JsonArray(p.Site, p.Locale, Sql.Id(p.Entry)))).ConfigureAwait(false)).ToHashSet();

    public async ValueTask<StatisticsStored> GetStoredAsync(StatisticsValueKind kind, string site, DateOnly day, IReadOnlyCollection<StatisticsValue> values, CancellationToken ct)
    {
        // Distinct keys: several bots may have asked for one path.
        var (from, text, entry, condition) = kind switch
        {
            StatisticsValueKind.Term => ("statistics_searches", "locale, term", "NULL", "term <> '*'"),
            StatisticsValueKind.Referrer => ("statistics_referrers", "'', host", "NULL", "host <> '*' AND host <> ''"),
            StatisticsValueKind.MissingForPeople => ("statistics_missing", "locale, path", "NULL", "path <> '*' AND bot = ''"),
            StatisticsValueKind.MissingForBots => ("statistics_missing", "locale, path", "NULL", "path <> '*' AND bot <> ''"),
            _ => ("statistics_search_clicks", "locale, term", "entry_id", "TRUE"),
        };
        var rows = await ListAsync(
            $"""
            WITH s(locale, value, entry_id) AS MATERIALIZED (SELECT DISTINCT {text}, {entry} FROM {from} WHERE site_id = $1 AND day = $2 AND {condition}),
                 k(locale, value, entry_id) AS MATERIALIZED (SELECT value ->> 0, value ->> 1, value ->> 2 FROM json_each($3))
            SELECT count(*), NULL, NULL, NULL FROM s
            UNION ALL
            SELECT 0, s.locale, s.value, s.entry_id FROM s WHERE (s.locale, s.value, coalesce(s.entry_id, '')) IN (SELECT locale, value, coalesce(entry_id, '') FROM k)
            """,
            r => (Count: r.GetInt64(0), Value: r.IsDBNull(1) ? (StatisticsValue?)null : new StatisticsValue(r.GetString(1), r.GetString(2), r.GetUuid(3))), ct,
            Sql.Text(site), Date(day), Rows(values, v => new JsonArray(v.Locale, v.Text, v.Entry is { } id ? Sql.Id(id) : null))).ConfigureAwait(false);
        return new StatisticsStored((int)rows.Sum(r => r.Count), rows.Where(r => r.Value is not null).Select(r => r.Value!.Value).ToHashSet());
    }

    public async ValueTask AddAsync(StatisticsCounts counts, CancellationToken ct)
    {
        // One writer at a time: no order to keep, and each statement carries its rows as JSON. `WHERE TRUE` ends the select, which `ON` would go on with.
        if (counts.Views.Count > 0)
        {
            await ExecuteAsync(
                """
                INSERT INTO statistics_views AS t (site_id, day, locale, entry_id, views, entrances)
                SELECT value ->> 0, value ->> 1, value ->> 2, value ->> 3, value ->> 4, value ->> 5 FROM json_each($1) WHERE TRUE
                ON CONFLICT (site_id, day, locale, entry_id) DO UPDATE SET views = t.views + EXCLUDED.views, entrances = t.entrances + EXCLUDED.entrances
                """,
                ct, Rows(counts.Views, r => new JsonArray(r.Site, Day(r.Day), r.Locale, Sql.Id(r.Entry), r.Views, r.Entrances))).ConfigureAwait(false);
        }
        if (counts.Referrers.Count > 0)
        {
            await ExecuteAsync(
                """
                INSERT INTO statistics_referrers AS t (site_id, day, host, entrances)
                SELECT value ->> 0, value ->> 1, value ->> 2, value ->> 3 FROM json_each($1) WHERE TRUE
                ON CONFLICT (site_id, day, host) DO UPDATE SET entrances = t.entrances + EXCLUDED.entrances
                """,
                ct, Rows(counts.Referrers, r => new JsonArray(r.Site, Day(r.Day), r.Host, r.Entrances))).ConfigureAwait(false);
        }
        if (counts.Searches.Count > 0)
        {
            await ExecuteAsync(
                """
                INSERT INTO statistics_searches AS t (site_id, day, locale, term, searches, without_results, clicks, results)
                SELECT value ->> 0, value ->> 1, value ->> 2, value ->> 3, value ->> 4, value ->> 5, value ->> 6, value ->> 7 FROM json_each($1) WHERE TRUE
                ON CONFLICT (site_id, day, locale, term) DO UPDATE SET
                    searches = t.searches + EXCLUDED.searches, without_results = t.without_results + EXCLUDED.without_results, clicks = t.clicks + EXCLUDED.clicks,
                    results = CASE WHEN EXCLUDED.searches > 0 THEN EXCLUDED.results ELSE t.results END
                """,
                ct, Rows(counts.Searches, r => new JsonArray(r.Site, Day(r.Day), r.Locale, r.Term, r.Searches, r.WithoutResults, r.Clicks, r.Results))).ConfigureAwait(false);
        }
        if (counts.Clicks.Count > 0)
        {
            await ExecuteAsync(
                """
                INSERT INTO statistics_search_clicks AS t (site_id, day, locale, term, entry_id, clicks)
                SELECT value ->> 0, value ->> 1, value ->> 2, value ->> 3, value ->> 4, value ->> 5 FROM json_each($1) WHERE TRUE
                ON CONFLICT (site_id, day, locale, term, entry_id) DO UPDATE SET clicks = t.clicks + EXCLUDED.clicks
                """,
                ct, Rows(counts.Clicks, r => new JsonArray(r.Site, Day(r.Day), r.Locale, r.Term, Sql.Id(r.Entry), r.Clicks))).ConfigureAwait(false);
        }
        if (counts.Missing.Count > 0)
        {
            await ExecuteAsync(
                """
                INSERT INTO statistics_missing AS t (site_id, day, locale, path, bot, requests)
                SELECT value ->> 0, value ->> 1, value ->> 2, value ->> 3, value ->> 4, value ->> 5 FROM json_each($1) WHERE TRUE
                ON CONFLICT (site_id, day, locale, path, bot) DO UPDATE SET requests = t.requests + EXCLUDED.requests
                """,
                ct, Rows(counts.Missing, r => new JsonArray(r.Site, Day(r.Day), r.Locale, r.Path, r.Bot, r.Requests))).ConfigureAwait(false);
        }
        if (counts.Fetches.Count > 0)
        {
            var rows = Rows(counts.Fetches, r => new JsonArray(r.Site, Day(r.Day), r.Locale, Sql.Id(r.Entry), r.Bot, r.Fetches, Sql.TimeText(r.LastFetched)));
            var json = (string)rows.Value!;
            await ExecuteAsync(
                """
                INSERT INTO statistics_bots AS t (site_id, day, bot, fetches)
                SELECT value ->> 0, value ->> 1, value ->> 4, sum(value ->> 5) FROM json_each($1) WHERE TRUE GROUP BY 1, 2, 3
                ON CONFLICT (site_id, day, bot) DO UPDATE SET fetches = t.fetches + EXCLUDED.fetches
                """,
                ct, rows).ConfigureAwait(false);
            await ExecuteAsync(
                """
                INSERT INTO statistics_bot_pages AS t (site_id, day, locale, entry_id, bot, fetches)
                SELECT value ->> 0, value ->> 1, value ->> 2, value ->> 3, value ->> 4, value ->> 5 FROM json_each($1) WHERE TRUE
                ON CONFLICT (site_id, day, locale, entry_id, bot) DO UPDATE SET fetches = t.fetches + EXCLUDED.fetches
                """,
                ct, Sql.Text(json)).ConfigureAwait(false);
            await ExecuteAsync(
                """
                INSERT INTO statistics_bot_latest AS t (site_id, locale, entry_id, bot, last_fetched)
                SELECT value ->> 0, value ->> 2, value ->> 3, value ->> 4, max(value ->> 6) FROM json_each($1) WHERE TRUE GROUP BY 1, 2, 3, 4
                ON CONFLICT (site_id, locale, entry_id, bot) DO UPDATE SET last_fetched = max(t.last_fetched, EXCLUDED.last_fetched)
                """,
                ct, Sql.Text(json)).ConfigureAwait(false);
        }
    }

    public async ValueTask<StatisticsCollected> GetCollectedAsync(string site, CancellationToken ct)
    {
        // Each is one probe from an end of the key (statistics_missing's steps over the other kind's rows).
        static string End(string order, params string[] sources) =>
            $"(SELECT {(order == "ASC" ? "min" : "max")}(d) FROM ({string.Join(" UNION ALL ", sources.Select(s => $"SELECT * FROM (SELECT day AS d FROM {s} ORDER BY day {order} LIMIT 1)"))}))";
        string[] people = ["statistics_views WHERE site_id = $1", "statistics_missing WHERE site_id = $1 AND bot = ''"];
        string[] search = ["statistics_searches WHERE site_id = $1"];
        string[] bots = ["statistics_bots WHERE site_id = $1", "statistics_missing WHERE site_id = $1 AND bot <> ''"];
        return (await SingleAsync(
            $"SELECT {End("ASC", people)}, {End("DESC", people)}, {End("ASC", search)}, {End("DESC", search)}, {End("ASC", bots)}, {End("DESC", bots)}",
            r => new StatisticsCollected(DayOrNull(r, 0), DayOrNull(r, 1), DayOrNull(r, 2), DayOrNull(r, 3), DayOrNull(r, 4), DayOrNull(r, 5)), ct, Sql.Text(site)).ConfigureAwait(false))!;
    }

    public async ValueTask<IReadOnlyList<StatisticsViewDay>> GetViewDaysAsync(string site, StatisticsPeriod period, CancellationToken ct) =>
        await ListAsync(
            "SELECT day, sum(views), sum(entrances) FROM statistics_views WHERE site_id = $1 AND day BETWEEN $2 AND $3 GROUP BY day ORDER BY day",
            r => new StatisticsViewDay(DayOf(r, 0), r.GetInt64(1), r.GetInt64(2)), ct, Sql.Text(site), Date(period.From), Date(period.To)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsBotDay>> GetBotDaysAsync(string site, StatisticsPeriod period, CancellationToken ct) =>
        await ListAsync(
            "SELECT day, bot, fetches FROM statistics_bots WHERE site_id = $1 AND day BETWEEN $2 AND $3 ORDER BY day, bot",
            r => new StatisticsBotDay(DayOf(r, 0), r.GetString(1), r.GetInt64(2)), ct, Sql.Text(site), Date(period.From), Date(period.To)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsReferrerTotal>> GetReferrersAsync(string site, StatisticsPeriod period, CancellationToken ct) =>
        await ListAsync(
            "SELECT host, sum(entrances) FROM statistics_referrers WHERE site_id = $1 AND day BETWEEN $2 AND $3 GROUP BY host",
            r => new StatisticsReferrerTotal(r.GetString(0), r.GetInt64(1)), ct, Sql.Text(site), Date(period.From), Date(period.To)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsSearchTotal>> GetSearchesAsync(StatisticsSearchQuery query, CancellationToken ct)
    {
        var filter = query.Filter switch
        {
            StatisticsSearchFilter.WithoutResults => "results = 0",
            StatisticsSearchFilter.FewClicks => "results > 0 AND clicks * 10 <= searches",
            _ => "TRUE",
        };
        return await ListAsync(
            $"""
            WITH s AS (
                SELECT locale, term, sum(searches) AS searches, sum(without_results) AS without_results, sum(clicks) AS clicks,
                       -- What the latest day with a search gave: the day is ten characters, and one row has it.
                       CAST(substr(max(CASE WHEN searches > 0 THEN day || ' ' || results END), 12) AS INTEGER) AS results
                FROM statistics_searches
                WHERE site_id = $1 AND day BETWEEN $2 AND $3 AND ($4 IS NULL OR locale = $4) AND ($5 IS NULL OR term = $5) AND term <> '*'
                GROUP BY locale, term HAVING sum(searches) >= $6
            )
            SELECT locale, term, searches, without_results, clicks, results FROM s
            WHERE {filter} AND {After("searches", "locale || ':' || term", 7)}
            ORDER BY min(searches, $7) DESC, locale || ':' || term LIMIT $10
            """,
            r => new StatisticsSearchTotal(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5)), ct,
            [Sql.Text(query.Site), Date(query.Period.From), Date(query.Period.To), Sql.Text(query.Locale), Sql.Text(query.Term), Sql.Long(query.AtLeast),
                .. Rank(query.CountedTo, query.After), Sql.Int(query.Limit)]).ConfigureAwait(false);
    }

    public async ValueTask<(long Hidden, long Other)> GetOtherSearchesAsync(string site, StatisticsPeriod period, string? locale, int atLeast, CancellationToken ct) =>
        (await ListAsync(
            """
            WITH s AS (SELECT term, sum(searches) AS n FROM statistics_searches
                       WHERE site_id = $1 AND day BETWEEN $2 AND $3 AND ($4 IS NULL OR locale = $4) GROUP BY locale, term)
            SELECT coalesce(sum(n) FILTER (WHERE term <> '*' AND n < $5), 0), coalesce(sum(n) FILTER (WHERE term = '*'), 0) FROM s
            """,
            r => (r.GetInt64(0), r.GetInt64(1)), ct, Sql.Text(site), Date(period.From), Date(period.To), Sql.Text(locale), Sql.Long(atLeast)).ConfigureAwait(false))[0];

    public async ValueTask<IReadOnlyList<StatisticsClickTotal>> GetClicksAsync(string site, StatisticsPeriod period, IReadOnlyCollection<(string Locale, string Term)> terms, int perTerm,
        CancellationToken ct) =>
        terms.Count == 0 ? [] : await ListAsync(
            """
            WITH c AS (
                SELECT t.locale, t.term, t.entry_id, sum(t.clicks) AS n FROM statistics_search_clicks t
                WHERE t.site_id = $1 AND t.day BETWEEN $2 AND $3 AND (t.locale, t.term) IN (SELECT value ->> 0, value ->> 1 FROM json_each($4))
                GROUP BY t.locale, t.term, t.entry_id
            )
            SELECT locale, term, entry_id, n FROM (SELECT *, row_number() OVER (PARTITION BY locale, term ORDER BY n DESC, entry_id) AS i FROM c)
            WHERE i <= $5 ORDER BY locale, term, i
            """,
            r => new StatisticsClickTotal(r.GetString(0), r.GetString(1), r.GetGuid(2), r.GetInt64(3)), ct, Sql.Text(site), Date(period.From), Date(period.To),
            Rows(terms, t => new JsonArray(t.Locale, t.Term)), Sql.Int(perTerm)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsMissingTotal>> GetMissingAsync(StatisticsMissingQuery query, CancellationToken ct) =>
        await ListAsync(
            $"""
            WITH s AS (
                SELECT locale, path, sum(requests) AS requests FROM statistics_missing
                WHERE site_id = $1 AND day BETWEEN $2 AND $3 AND ($4 IS NULL OR locale = $4) AND ($5 IS NULL OR path IN (SELECT value FROM json_each($5))) AND path <> '*'
                  AND {(query.Bots is null ? "bot = '' AND $11 IS NULL" : "bot <> '' AND ($11 IS NULL OR bot IN (SELECT value FROM json_each($11)))")}
                GROUP BY locale, path HAVING sum(requests) >= $6
            )
            SELECT locale, path, requests FROM s WHERE {After("requests", "locale || ':' || path", 7)}
            ORDER BY min(requests, $7) DESC, locale || ':' || path LIMIT $10
            """,
            r => new StatisticsMissingTotal(r.GetString(0), r.GetString(1), r.GetInt64(2)), ct,
            [Sql.Text(query.Site), Date(query.Period.From), Date(query.Period.To), Sql.Text(query.Locale), query.Paths is { } paths ? Sql.TextArray(paths) : Sql.NullTextArray(), Sql.Long(query.AtLeast),
                .. Rank(query.CountedTo, query.After), Sql.Int(query.Limit), query.Bots?.Names is { } names ? Sql.TextArray(names) : Sql.NullTextArray()]).ConfigureAwait(false);

    public async ValueTask<long> GetOtherMissingAsync(string site, StatisticsPeriod period, bool bots, CancellationToken ct) =>
        (await ListAsync(
            $"SELECT coalesce(sum(requests), 0) FROM statistics_missing WHERE site_id = $1 AND day BETWEEN $2 AND $3 AND path = '*' AND bot {(bots ? "<>" : "=")} ''",
            r => r.GetInt64(0), ct, Sql.Text(site), Date(period.From), Date(period.To)).ConfigureAwait(false))[0];

    public async ValueTask<IReadOnlyList<StatisticsMissingBot>> GetMissingBotsAsync(string site, StatisticsPeriod period, IReadOnlyCollection<(string Locale, string Path)> addresses,
        CancellationToken ct) =>
        addresses.Count == 0 ? [] : await ListAsync(
            """
            SELECT t.locale, t.path, t.bot, sum(t.requests) AS n FROM statistics_missing t
            WHERE t.site_id = $1 AND t.day BETWEEN $2 AND $3 AND t.bot <> '' AND (t.locale, t.path) IN (SELECT value ->> 0, value ->> 1 FROM json_each($4))
            GROUP BY t.locale, t.path, t.bot ORDER BY n DESC, t.bot
            """,
            r => new StatisticsMissingBot(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3)), ct, Sql.Text(site), Date(period.From), Date(period.To),
            Rows(addresses, a => new JsonArray(a.Locale, a.Path))).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsPageTotal>> GetPagesAsync(StatisticsPageQuery query, CancellationToken ct)
    {
        var (count, table, bots) = query.FetchedBy is null
            ? ("views", "statistics_views", "$11 IS NULL")
            : ("fetches", "statistics_bot_pages", "bot IN (SELECT value FROM json_each($11))");
        string Latest(string column) =>
            $"(SELECT {column} FROM statistics_bot_latest b WHERE b.site_id = $1 AND b.locale = c.locale AND b.entry_id = c.entry_id AND b.bot IN (SELECT value FROM json_each($13)) ORDER BY b.last_fetched DESC, b.bot LIMIT 1)";
        return await ListAsync(
            $"""
            WITH c AS (
                SELECT locale, entry_id, sum({count}) AS n FROM {table}
                WHERE site_id = $1 AND day BETWEEN $2 AND $3 AND ($4 IS NULL OR locale = $4) AND ($5 IS NULL OR entry_id = $5) AND {bots}
                GROUP BY locale, entry_id HAVING sum({count}) >= $6
            ), p AS (
                SELECT c.locale, c.entry_id, c.n, (SELECT max(d.published_at) FROM published_documents d WHERE d.entry_id = c.entry_id AND d.locale = c.locale AND (d.site_id = $1 OR d.site_id IS NULL)) AS published_at,
                       {Latest("b.bot")} AS bot, {Latest("b.last_fetched")} AS last_fetched FROM c
            )
            SELECT entry_id, locale, n, published_at, bot, last_fetched FROM p
            WHERE published_at < $12 AND {(query.FetchedBy is null ? "TRUE" : "last_fetched < published_at")} AND {After("n", "locale || ':' || entry_id", 7)}
            ORDER BY min(n, $7) DESC, locale || ':' || entry_id LIMIT $10
            """,
            r => new StatisticsPageTotal(r.GetGuid(0), r.GetString(1), r.GetInt64(2), r.GetTime(3), r.GetText(4), r.GetTimeOrNull(5)), ct,
            [Sql.Text(query.Site), Date(query.Period.From), Date(query.Period.To), Sql.Text(query.Page?.Locale), Sql.Uuid(query.Page?.Entry), Sql.Long(query.AtLeast),
                .. Rank(query.CountedTo, query.After), Sql.Int(query.Limit), query.FetchedBy is { } by ? Sql.TextArray(by) : Sql.NullTextArray(), Sql.Time(query.PublishedBefore),
                Sql.TextArray(query.Since)]).ConfigureAwait(false);
    }

    public async ValueTask<StatisticsPageList> ListPagesAsync(StatisticsPageListQuery query, CancellationToken ct)
    {
        var filters = Enum.GetValues<StatisticsPageFilter>();
        var counts = query.Counts ? string.Join(", ", filters.Select(f => $"count(*) FILTER (WHERE {query.Condition(f, "$10", "$11")})")) + " FROM p" : string.Join(", ", filters.Select(_ => "0"));
        var rank = query.ByFetches ? "fetches" : "views";
        var searched = query.Counts || query.Filter is StatisticsPageFilter.ChangedSinceAiSearch or StatisticsPageFilter.NeverFetchedByAiSearch;
        // Titles are looked up only for the rows the answer can have: those with as high a count as the last of it, and those with the cursor row's.
        // A type without variants has its title with what its locales share. The row a cursor names is found again by its key, so the cursor tells nobody its title.
        static string Title(string entry, string locale, string type) =>
            $"SELECT t.title_key FROM entry_find_keys t WHERE t.entry_id = {entry} AND NOT t.shared AND t.locale = CASE WHEN {type} IN (SELECT value FROM json_each($3)) THEN {locale} ELSE '' END";
        var rows = await ListAsync(
            $"""
            WITH v AS MATERIALIZED (
                SELECT entry_id, locale, coalesce(sum(views) FILTER (WHERE day >= $6), 0) AS views, coalesce(sum(views) FILTER (WHERE day >= $6 AND day < $7), 0) AS views_whole,
                       coalesce(sum(views) FILTER (WHERE day < $6), 0) AS views_before
                FROM statistics_views WHERE site_id = $1 AND day BETWEEN $5 AND $7 AND ($4 IS NULL OR locale = $4) GROUP BY entry_id, locale
            ), f AS MATERIALIZED (
                SELECT entry_id, locale, coalesce(sum(fetches) FILTER (WHERE day >= $6), 0) AS fetches, coalesce(sum(fetches) FILTER (WHERE day >= $6 AND day < $7), 0) AS fetches_whole,
                       coalesce(sum(fetches) FILTER (WHERE day < $6), 0) AS fetches_before
                FROM statistics_bot_pages WHERE site_id = $1 AND day BETWEEN {(query.FetchesCompare ? "$5" : "$6")} AND $7 AND ($4 IS NULL OR locale = $4) AND bot IN (SELECT value FROM json_each($8)) GROUP BY entry_id, locale
            ), l AS MATERIALIZED (
                SELECT entry_id, locale, max(last_fetched) AS last_fetched FROM statistics_bot_latest WHERE site_id = $1 AND ($4 IS NULL OR locale = $4) AND bot IN (SELECT value FROM json_each($9)) GROUP BY entry_id, locale {(searched ? "" : "LIMIT 0")}
            ), p AS MATERIALIZED (
                SELECT d.entry_id, d.locale, d.type, d.published_at, coalesce(v.views, 0) AS views, coalesce(v.views_whole, 0) AS views_whole, coalesce(v.views_before, 0) AS views_before,
                       coalesce(f.fetches, 0) AS fetches, coalesce(f.fetches_whole, 0) AS fetches_whole, coalesce(f.fetches_before, 0) AS fetches_before, l.last_fetched
                FROM published_documents d
                LEFT JOIN v ON v.entry_id = d.entry_id AND v.locale = d.locale LEFT JOIN f ON f.entry_id = d.entry_id AND f.locale = d.locale LEFT JOIN l ON l.entry_id = d.entry_id AND l.locale = d.locale
                WHERE d.site_id = $1 AND d.type IN (SELECT value FROM json_each($2)) AND ($4 IS NULL OR d.locale = $4)
            ), c AS (SELECT {counts}),
            a AS MATERIALIZED (
                SELECT ({Title("e.id", "$13", "e.type")}) AS title_key FROM (SELECT 1) one LEFT JOIN entries e ON e.id = $14
            ), t AS MATERIALIZED (
                SELECT coalesce(min(n), 0) AS least FROM (
                    SELECT {rank} AS n FROM p WHERE {query.Condition(query.Filter, "$10", "$11")} AND ($14 IS NULL OR {rank} < $12) ORDER BY {rank} DESC LIMIT $15) n
            ), r AS (
                SELECT p.*, k.title_key FROM p LEFT JOIN entry_find_keys k ON k.entry_id = p.entry_id AND NOT k.shared AND k.locale = CASE WHEN p.type IN (SELECT value FROM json_each($3)) THEN p.locale ELSE '' END
                WHERE {query.Condition(query.Filter, "$10", "$11")} AND ((p.{rank} >= (SELECT least FROM t) AND ($14 IS NULL OR p.{rank} < $12)) OR ($14 IS NOT NULL AND p.{rank} = $12))
            ), s AS (
                SELECT r.*, row_number() OVER (ORDER BY {rank} DESC, title_key IS NULL, title_key, entry_id, locale) AS i FROM r
                WHERE $14 IS NULL OR {rank} < $12 OR (title_key IS NULL, coalesce(title_key, ''), entry_id, locale) > (SELECT a.title_key IS NULL, coalesce(a.title_key, ''), $14, $13 FROM a)
                ORDER BY i LIMIT $15
            )
            SELECT c.*, s.entry_id, s.locale, s.views, s.views_whole, s.views_before, s.fetches, s.published_at FROM c LEFT JOIN s ON TRUE ORDER BY s.i
            """,
            r => (Counts: filters.ToDictionary(f => f, f => r.GetInt64((int)f)), Row: r.IsDBNull(7) ? null
                : new StatisticsPageListRow(r.GetGuid(7), r.GetString(8), r.GetInt64(9), r.GetInt64(10), r.GetInt64(11), r.GetInt64(12), r.GetTime(13))), ct,
            [Sql.Text(query.Site), Sql.TextArray(query.Types.Keys), Sql.TextArray(query.Types.Where(t => t.Value).Select(t => t.Key)), Sql.Text(query.Locale),
                Date(query.Before.From), Date(query.Period.From), Date(query.Period.To), Sql.TextArray(query.Ai), Sql.TextArray(query.AiSearch),
                Sql.Time(query.AiSearchBefore), Sql.Time(query.UpdatedBefore), .. At(query.After), Sql.Int(query.Limit)]).ConfigureAwait(false);
        return new StatisticsPageList([.. rows.Where(r => r.Row is not null).Select(r => r.Row!)], query.Counts ? rows[0].Counts : null);
    }

    public async ValueTask<IReadOnlyDictionary<string, DateTimeOffset>> GetPublishTimesAsync(string site, Guid entry, CancellationToken ct) =>
        (await ListAsync("SELECT locale, max(published_at) FROM published_documents WHERE entry_id = $2 AND (site_id = $1 OR site_id IS NULL) GROUP BY locale",
            r => (Locale: r.GetString(0), At: r.GetTime(1)), ct, Sql.Text(site), Sql.Uuid(entry)).ConfigureAwait(false)).ToDictionary(r => r.Locale, r => r.At, StringComparer.Ordinal);

    public async ValueTask<IReadOnlyList<StatisticsEntryViews>> GetEntryViewsAsync(string site, IReadOnlyCollection<Guid> entries, StatisticsPeriod period, CancellationToken ct) =>
        entries.Count == 0 ? [] : await ListAsync(
            "SELECT entry_id, locale, day, views, entrances FROM statistics_views WHERE entry_id IN (SELECT value FROM json_each($2)) AND day BETWEEN $3 AND $4 AND site_id = $1",
            r => new StatisticsEntryViews(r.GetGuid(0), r.GetString(1), DayOf(r, 2), r.GetInt64(3), r.GetInt64(4)), ct,
            Sql.Text(site), Sql.UuidArray(entries), Date(period.From), Date(period.To)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsEntryFetches>> GetEntryFetchesAsync(string site, Guid entry, StatisticsPeriod period, CancellationToken ct) =>
        await ListAsync(
            "SELECT locale, day, bot, fetches FROM statistics_bot_pages WHERE entry_id = $2 AND day BETWEEN $3 AND $4 AND site_id = $1",
            r => new StatisticsEntryFetches(r.GetString(0), DayOf(r, 1), r.GetString(2), r.GetInt64(3)), ct,
            Sql.Text(site), Sql.Uuid(entry), Date(period.From), Date(period.To)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsLatestFetch>> GetLatestFetchesAsync(string site, IReadOnlyCollection<Guid> entries, IReadOnlyCollection<string> locales, CancellationToken ct) =>
        entries.Count == 0 ? [] : await ListAsync(
            "SELECT entry_id, locale, bot, last_fetched FROM statistics_bot_latest WHERE site_id = $1 AND locale IN (SELECT value FROM json_each($3)) AND entry_id IN (SELECT value FROM json_each($2))",
            r => new StatisticsLatestFetch(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetTime(3)), ct, Sql.Text(site), Sql.UuidArray(entries), Sql.TextArray(locales)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsClickTotal>> GetEntryTermsAsync(string site, Guid entry, IReadOnlyCollection<string> locales, StatisticsPeriod period, int atLeast, int limit,
        CancellationToken ct) =>
        await ListAsync(
            """
            WITH c AS (
                SELECT locale, term, sum(clicks) AS n FROM statistics_search_clicks
                WHERE entry_id = $2 AND day BETWEEN $4 AND $5 AND site_id = $1 AND locale IN (SELECT value FROM json_each($3)) GROUP BY locale, term
            )
            SELECT c.locale, c.term, c.n FROM c
            WHERE (SELECT sum(s.searches) FROM statistics_searches s WHERE s.site_id = $1 AND s.day BETWEEN $4 AND $5 AND s.locale = c.locale AND s.term = c.term) >= $6
            ORDER BY c.n DESC, c.locale || ':' || c.term LIMIT $7
            """,
            r => new StatisticsClickTotal(r.GetString(0), r.GetString(1), entry, r.GetInt64(2)), ct, Sql.Text(site), Sql.Uuid(entry), Sql.TextArray(locales), Date(period.From), Date(period.To),
            Sql.Long(atLeast), Sql.Int(limit)).ConfigureAwait(false);

    /// <summary>The row a page of <see cref="ListPagesAsync"/> starts after: its count, locale and entry.</summary>
    private static SqliteParameter[] At(StatisticsAfter? after)
    {
        var key = after?.Key.Split(':', 2);
        return [Sql.Long(after?.Count ?? 0), Sql.Text(key?[0]), Sql.Uuid(key is null ? null : Guid.ParseExact(key[1], "D"))];
    }

    public async ValueTask<IReadOnlyList<StatisticsAddress>> FindAddressesAsync(string site, IReadOnlyCollection<string> segments, IReadOnlyCollection<string> parents, int perParent,
        CancellationToken ct) =>
        segments.Count == 0 && parents.Count == 0 ? [] : await ListAsync(
            $"""
            WITH a AS MATERIALIZED (
                SELECT entry_id, locale, parent, substr(path, length(parent) + 1) AS segment
                FROM (SELECT r.*, rtrim(r.path, replace(r.path, '/', '')) AS parent FROM ({RouteSql.Canonical}) r WHERE r.site_id = $1)
                WHERE parent IN (SELECT value FROM json_each($3)) OR substr(path, length(parent) + 1) IN (SELECT value FROM json_each($2))
            )
            SELECT DISTINCT entry_id, locale, parent, segment FROM (
                SELECT *, row_number() OVER (PARTITION BY locale, segment ORDER BY parent) AS s, row_number() OVER (PARTITION BY locale, parent ORDER BY segment) AS p FROM a)
            WHERE (segment IN (SELECT value FROM json_each($2)) AND s <= 2) OR (parent IN (SELECT value FROM json_each($3)) AND p <= $4)
            """,
            r => new StatisticsAddress(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3)), ct,
            Sql.Text(site), Sql.TextArray(segments), Sql.TextArray(parents), Sql.Int(perParent)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsDismissal>> GetDismissalsAsync(string site, CancellationToken ct) =>
        await ListAsync("SELECT finding, count, dismissed_at, dismissed_by FROM statistics_dismissals WHERE site_id = $1",
            r => new StatisticsDismissal(r.GetString(0), r.GetInt64(1), r.GetTime(2), r.GetActor(3)), ct, Sql.Text(site)).ConfigureAwait(false);

    public async ValueTask SetDismissalAsync(string site, StatisticsDismissal dismissal, CancellationToken ct) =>
        await ExecuteAsync(
            """
            INSERT INTO statistics_dismissals (site_id, finding, count, dismissed_at, dismissed_by) VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (site_id, finding) DO UPDATE SET count = EXCLUDED.count, dismissed_at = EXCLUDED.dismissed_at, dismissed_by = EXCLUDED.dismissed_by
            """,
            ct, Sql.Text(site), Sql.Text(dismissal.Finding), Sql.Long(dismissal.Count), Sql.Time(dismissal.At), Sql.Actor(dismissal.By)).ConfigureAwait(false);

    public async ValueTask<bool> RemoveDismissalAsync(string site, string finding, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM statistics_dismissals WHERE site_id = $1 AND finding = $2", ct, Sql.Text(site), Sql.Text(finding)).ConfigureAwait(false) > 0;

    public async ValueTask<int> PruneAsync(StatisticsTable table, StatisticsRetention retention, int batch, CancellationToken ct)
    {
        var (name, keys, past, entry) = table switch
        {
            StatisticsTable.Views => ("statistics_views", "site_id, day, locale, entry_id", "day < $1", true),
            StatisticsTable.Referrers => ("statistics_referrers", "site_id, day, host", "day < $1", false),
            StatisticsTable.Searches => ("statistics_searches", "site_id, day, locale, term", "day < $1", false),
            StatisticsTable.SearchClicks => ("statistics_search_clicks", "site_id, day, locale, term, entry_id", "day < $1", true),
            StatisticsTable.Missing => ("statistics_missing", "site_id, day, locale, path, bot", "day < $1", false),
            StatisticsTable.Bots => ("statistics_bots", "site_id, day, bot", "day < $1", false),
            StatisticsTable.BotPages => ("statistics_bot_pages", "site_id, day, locale, entry_id, bot", "day < $1", true),
            StatisticsTable.BotLatest => ("statistics_bot_latest", "site_id, locale, entry_id, bot", "last_fetched < $1", true),
            _ => ("statistics_dismissals", "site_id, finding", $"dismissed_at < $1 OR {Unsaid}", false),
        };
        var before = table switch
        {
            StatisticsTable.Searches or StatisticsTable.SearchClicks => Date(retention.Searches),
            StatisticsTable.Missing => Date(retention.Missing),
            StatisticsTable.BotPages => Date(retention.BotPages),
            StatisticsTable.BotLatest => Sql.Time(new DateTimeOffset(retention.Totals.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)),
            StatisticsTable.Dismissals => Sql.Time(retention.Dismissals),
            _ => Date(retention.Totals),
        };
        return await ExecuteAsync(
            $"""
            DELETE FROM {name} WHERE ({keys}) IN (
                SELECT {keys} FROM {name} AS t
                WHERE {past} OR (t.site_id NOT IN (SELECT value FROM json_each($2)) AND NOT EXISTS (SELECT 1 FROM sites s WHERE s.id = t.site_id))
                  {(entry ? "OR NOT EXISTS (SELECT 1 FROM entries e WHERE e.id = t.entry_id)" : "")}
                LIMIT $3)
            """,
            ct, before, Sql.TextArray(retention.ServedSites), Sql.Int(batch)).ConfigureAwait(false);
    }

    /// <summary>
    /// A dismissal of a finding about a text (its id is <c>kind:locale:text</c>) of which no count is left: the text isn't kept longer in
    /// what somebody put away than where it was counted.
    /// </summary>
    private const string Unsaid = """
        (t.finding GLOB 'search*' AND NOT EXISTS (
            SELECT 1 FROM statistics_searches s WHERE s.site_id = t.site_id AND s.locale || ':' || s.term = substr(t.finding, instr(t.finding, ':') + 1))
         OR t.finding GLOB 'missing*' AND NOT EXISTS (
            SELECT 1 FROM statistics_missing m WHERE m.site_id = t.site_id AND m.locale || ':' || m.path = substr(t.finding, instr(t.finding, ':') + 1)))
        """;

    /// <summary>The rows after one in the lists' order; parameters <paramref name="first"/> to <paramref name="first"/> + 2 are what counts count to, the row's count and its key.</summary>
    private static string After(string count, string key, int first) =>
        $"(${first + 2} IS NULL OR min({count}, ${first}) < ${first + 1} OR (min({count}, ${first}) = ${first + 1} AND {key} > ${first + 2}))";

    private static SqliteParameter[] Rank(long countedTo, StatisticsAfter? after) => [Sql.Long(countedTo), Sql.Long(after?.Count ?? 0), Sql.Text(after?.Key)];

    /// <summary>Many rows as one parameter: a JSON list of lists, read with <c>json_each</c>.</summary>
    private static SqliteParameter Rows<T>(IEnumerable<T> rows, Func<T, JsonArray> row) => Sql.Text(new JsonArray([.. rows.Select(r => (JsonNode)row(r))]).ToJsonString());

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static SqliteParameter Date(DateOnly day) => Sql.Text(Day(day));

    private static DateOnly DayOf(SqliteDataReader reader, int ordinal) => DateOnly.ParseExact(reader.GetString(ordinal), "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly? DayOrNull(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : DayOf(reader, ordinal);
}
