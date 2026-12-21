using Npgsql;
using NpgsqlTypes;
using Aronia.Storage;

namespace Aronia.Postgres;

/// <summary>
/// The statistics module's totals on Postgres (docs/plans/statistics.md, item 8). No foreign keys: a count never holds up a
/// change to content. <see cref="EnsureAsync"/> makes the tables; a later change of shape is an <c>ALTER TABLE … IF NOT EXISTS</c>
/// there. <c>SqliteStatisticsStore</c> answers the same: a change to one is a change to both.
/// </summary>
internal sealed class PostgresStatisticsStore(NpgsqlConnection connection, NpgsqlTransaction? transaction, PendingWrites writes)
    : PostgresStoreBase(connection, transaction, writes), IStatisticsStore
{
    /// <summary>A row's key as a list compares it: by its bytes, whatever the database's collation.</summary>
    private static string Key(string text) => $"(locale || ':' || {text}) COLLATE \"C\"";

    /// <summary>When a page's variant was last published: a type without variants has its shared part's time.</summary>
    private const string PublishedAt =
        "(SELECT p.published_at FROM parts p WHERE p.entry_id = c.entry_id AND p.locale IN (c.locale, '') AND p.published_at IS NOT NULL ORDER BY p.locale COLLATE \"C\" DESC LIMIT 1)";

    public async ValueTask EnsureAsync(CancellationToken ct) =>
        // Hosts start together, and CREATE TABLE IF NOT EXISTS fails when two make the same table at once.
        await ExecuteAsync(
            """
            SELECT pg_advisory_xact_lock(hashtext('aronia.statistics'));
            CREATE TABLE IF NOT EXISTS statistics_views (
                site_id text NOT NULL, day date NOT NULL, locale text NOT NULL, entry_id uuid NOT NULL,
                views bigint NOT NULL DEFAULT 0, entrances bigint NOT NULL DEFAULT 0,
                PRIMARY KEY (site_id, day, locale, entry_id)
            );
            CREATE INDEX IF NOT EXISTS statistics_views_entry ON statistics_views (entry_id, day);
            CREATE TABLE IF NOT EXISTS statistics_referrers (
                site_id text NOT NULL, day date NOT NULL, host text NOT NULL,
                entrances bigint NOT NULL DEFAULT 0,
                PRIMARY KEY (site_id, day, host)
            );
            CREATE TABLE IF NOT EXISTS statistics_searches (
                site_id text NOT NULL, day date NOT NULL, locale text NOT NULL, term text NOT NULL,
                searches bigint NOT NULL DEFAULT 0, without_results bigint NOT NULL DEFAULT 0, clicks bigint NOT NULL DEFAULT 0, results bigint NOT NULL DEFAULT 0,
                PRIMARY KEY (site_id, day, locale, term)
            );
            CREATE TABLE IF NOT EXISTS statistics_search_clicks (
                site_id text NOT NULL, day date NOT NULL, locale text NOT NULL, term text NOT NULL, entry_id uuid NOT NULL,
                clicks bigint NOT NULL DEFAULT 0,
                PRIMARY KEY (site_id, day, locale, term, entry_id)
            );
            CREATE INDEX IF NOT EXISTS statistics_search_clicks_entry ON statistics_search_clicks (entry_id, day);
            CREATE TABLE IF NOT EXISTS statistics_missing (
                site_id text NOT NULL, day date NOT NULL, locale text NOT NULL, path text NOT NULL, bot text NOT NULL,
                requests bigint NOT NULL DEFAULT 0,
                PRIMARY KEY (site_id, day, locale, path, bot)
            );
            CREATE TABLE IF NOT EXISTS statistics_bots (
                site_id text NOT NULL, day date NOT NULL, bot text NOT NULL,
                fetches bigint NOT NULL DEFAULT 0,
                PRIMARY KEY (site_id, day, bot)
            );
            CREATE TABLE IF NOT EXISTS statistics_bot_pages (
                site_id text NOT NULL, day date NOT NULL, locale text NOT NULL, entry_id uuid NOT NULL, bot text NOT NULL,
                fetches bigint NOT NULL DEFAULT 0,
                PRIMARY KEY (site_id, day, locale, entry_id, bot)
            );
            CREATE INDEX IF NOT EXISTS statistics_bot_pages_entry ON statistics_bot_pages (entry_id, day);
            CREATE TABLE IF NOT EXISTS statistics_bot_latest (
                site_id text NOT NULL, locale text NOT NULL, entry_id uuid NOT NULL, bot text NOT NULL,
                last_fetched timestamptz NOT NULL,
                PRIMARY KEY (site_id, locale, entry_id, bot)
            );
            CREATE TABLE IF NOT EXISTS statistics_dismissals (
                site_id text NOT NULL, finding text NOT NULL,
                count bigint NOT NULL DEFAULT 0, dismissed_at timestamptz NOT NULL, dismissed_by jsonb NOT NULL,
                PRIMARY KEY (site_id, finding)
            )
            """, ct).ConfigureAwait(false);

    public async ValueTask<IReadOnlySet<StatisticsPage>> GetPublishedAsync(IReadOnlyCollection<StatisticsPage> pages, CancellationToken ct) =>
        pages.Count == 0 ? new HashSet<StatisticsPage>() : (await ListAsync(
            """
            SELECT k.site_id, k.locale, k.entry_id FROM unnest($1::text[], $2::text[], $3::uuid[]) AS k(site_id, locale, entry_id)
            WHERE EXISTS (SELECT 1 FROM published_documents d WHERE d.entry_id = k.entry_id AND d.locale = k.locale AND (d.site_id = k.site_id OR d.site_id IS NULL))
            """,
            r => new StatisticsPage(r.GetString(0), r.GetString(1), r.GetGuid(2)), ct,
            Sql.TextArray(pages.Select(p => p.Site)), Sql.TextArray(pages.Select(p => p.Locale)), Sql.UuidArray(pages.Select(p => p.Entry))).ConfigureAwait(false)).ToHashSet();

    public async ValueTask<StatisticsStored> GetStoredAsync(StatisticsValueKind kind, string site, DateOnly day, IReadOnlyCollection<StatisticsValue> values, CancellationToken ct)
    {
        // Distinct keys: several bots may have asked for one path.
        var (from, text, entry, condition) = kind switch
        {
            StatisticsValueKind.Term => ("statistics_searches", "locale, term", "NULL::uuid", "term <> '*'"),
            StatisticsValueKind.Referrer => ("statistics_referrers", "'' AS locale, host", "NULL::uuid", "host <> '*' AND host <> ''"),
            StatisticsValueKind.MissingForPeople => ("statistics_missing", "locale, path", "NULL::uuid", "path <> '*' AND bot = ''"),
            StatisticsValueKind.MissingForBots => ("statistics_missing", "locale, path", "NULL::uuid", "path <> '*' AND bot <> ''"),
            _ => ("statistics_search_clicks", "locale, term", "entry_id", "TRUE"),
        };
        var rows = await ListAsync(
            $"""
            WITH s(locale, value, entry_id) AS (SELECT DISTINCT {text}, {entry} FROM {from} WHERE site_id = $1 AND day = $2 AND {condition}),
                 k AS (SELECT * FROM unnest($3::text[], $4::text[], $5::uuid[]) AS k(locale, value, entry_id))
            SELECT (SELECT count(*) FROM s), s.locale, s.value, s.entry_id
            FROM (SELECT 1) one LEFT JOIN (s JOIN k ON k.locale = s.locale AND k.value = s.value AND k.entry_id IS NOT DISTINCT FROM s.entry_id) ON TRUE
            """,
            r => (Count: r.GetInt64(0), Value: r.IsDBNull(1) ? (StatisticsValue?)null : new StatisticsValue(r.GetString(1), r.GetString(2), r.GetUuid(3))), ct,
            Sql.Text(site), Date(day), Sql.TextArray(values.Select(v => v.Locale)), Sql.TextArray(values.Select(v => v.Text)), Sql.NullableUuidArray(values.Select(v => v.Entry)))
            .ConfigureAwait(false);
        return new StatisticsStored((int)rows[0].Count, rows.Where(r => r.Value is not null).Select(r => r.Value!.Value).ToHashSet());
    }

    public async ValueTask AddAsync(StatisticsCounts counts, CancellationToken ct)
    {
        var bytes = StringComparer.Ordinal;
        if (counts.Views.Count > 0)
        {
            var rows = counts.Views.OrderBy(r => r.Site, bytes).ThenBy(r => r.Day).ThenBy(r => r.Locale, bytes).ThenBy(r => r.Entry).ToList();
            await ExecuteAsync(
                """
                INSERT INTO statistics_views AS t (site_id, day, locale, entry_id, views, entrances)
                SELECT * FROM unnest($1::text[], $2::date[], $3::text[], $4::uuid[], $5::bigint[], $6::bigint[])
                ON CONFLICT (site_id, day, locale, entry_id) DO UPDATE SET views = t.views + EXCLUDED.views, entrances = t.entrances + EXCLUDED.entrances
                """,
                ct, Sql.TextArray(rows.Select(r => r.Site)), Dates(rows.Select(r => r.Day)), Sql.TextArray(rows.Select(r => r.Locale)), Sql.UuidArray(rows.Select(r => r.Entry)),
                Longs(rows.Select(r => r.Views)), Longs(rows.Select(r => r.Entrances))).ConfigureAwait(false);
        }
        if (counts.Referrers.Count > 0)
        {
            var rows = counts.Referrers.OrderBy(r => r.Site, bytes).ThenBy(r => r.Day).ThenBy(r => r.Host, bytes).ToList();
            await ExecuteAsync(
                """
                INSERT INTO statistics_referrers AS t (site_id, day, host, entrances)
                SELECT * FROM unnest($1::text[], $2::date[], $3::text[], $4::bigint[])
                ON CONFLICT (site_id, day, host) DO UPDATE SET entrances = t.entrances + EXCLUDED.entrances
                """,
                ct, Sql.TextArray(rows.Select(r => r.Site)), Dates(rows.Select(r => r.Day)), Sql.TextArray(rows.Select(r => r.Host)), Longs(rows.Select(r => r.Entrances))).ConfigureAwait(false);
        }
        if (counts.Searches.Count > 0)
        {
            var rows = counts.Searches.OrderBy(r => r.Site, bytes).ThenBy(r => r.Day).ThenBy(r => r.Locale, bytes).ThenBy(r => r.Term, bytes).ToList();
            await ExecuteAsync(
                """
                INSERT INTO statistics_searches AS t (site_id, day, locale, term, searches, without_results, clicks, results)
                SELECT * FROM unnest($1::text[], $2::date[], $3::text[], $4::text[], $5::bigint[], $6::bigint[], $7::bigint[], $8::bigint[])
                ON CONFLICT (site_id, day, locale, term) DO UPDATE SET
                    searches = t.searches + EXCLUDED.searches, without_results = t.without_results + EXCLUDED.without_results, clicks = t.clicks + EXCLUDED.clicks,
                    results = CASE WHEN EXCLUDED.searches > 0 THEN EXCLUDED.results ELSE t.results END
                """,
                ct, Sql.TextArray(rows.Select(r => r.Site)), Dates(rows.Select(r => r.Day)), Sql.TextArray(rows.Select(r => r.Locale)), Sql.TextArray(rows.Select(r => r.Term)),
                Longs(rows.Select(r => r.Searches)), Longs(rows.Select(r => r.WithoutResults)), Longs(rows.Select(r => r.Clicks)), Longs(rows.Select(r => r.Results))).ConfigureAwait(false);
        }
        if (counts.Clicks.Count > 0)
        {
            var rows = counts.Clicks.OrderBy(r => r.Site, bytes).ThenBy(r => r.Day).ThenBy(r => r.Locale, bytes).ThenBy(r => r.Term, bytes).ThenBy(r => r.Entry).ToList();
            await ExecuteAsync(
                """
                INSERT INTO statistics_search_clicks AS t (site_id, day, locale, term, entry_id, clicks)
                SELECT * FROM unnest($1::text[], $2::date[], $3::text[], $4::text[], $5::uuid[], $6::bigint[])
                ON CONFLICT (site_id, day, locale, term, entry_id) DO UPDATE SET clicks = t.clicks + EXCLUDED.clicks
                """,
                ct, Sql.TextArray(rows.Select(r => r.Site)), Dates(rows.Select(r => r.Day)), Sql.TextArray(rows.Select(r => r.Locale)), Sql.TextArray(rows.Select(r => r.Term)),
                Sql.UuidArray(rows.Select(r => r.Entry)), Longs(rows.Select(r => r.Clicks))).ConfigureAwait(false);
        }
        if (counts.Missing.Count > 0)
        {
            var rows = counts.Missing.OrderBy(r => r.Site, bytes).ThenBy(r => r.Day).ThenBy(r => r.Locale, bytes).ThenBy(r => r.Path, bytes).ThenBy(r => r.Bot, bytes).ToList();
            await ExecuteAsync(
                """
                INSERT INTO statistics_missing AS t (site_id, day, locale, path, bot, requests)
                SELECT * FROM unnest($1::text[], $2::date[], $3::text[], $4::text[], $5::text[], $6::bigint[])
                ON CONFLICT (site_id, day, locale, path, bot) DO UPDATE SET requests = t.requests + EXCLUDED.requests
                """,
                ct, Sql.TextArray(rows.Select(r => r.Site)), Dates(rows.Select(r => r.Day)), Sql.TextArray(rows.Select(r => r.Locale)), Sql.TextArray(rows.Select(r => r.Path)),
                Sql.TextArray(rows.Select(r => r.Bot)), Longs(rows.Select(r => r.Requests))).ConfigureAwait(false);
        }
        if (counts.Fetches.Count > 0)
        {
            var bots = counts.Fetches.GroupBy(r => (r.Site, r.Day, r.Bot)).OrderBy(g => g.Key.Site, bytes).ThenBy(g => g.Key.Day).ThenBy(g => g.Key.Bot, bytes).ToList();
            await ExecuteAsync(
                """
                INSERT INTO statistics_bots AS t (site_id, day, bot, fetches)
                SELECT * FROM unnest($1::text[], $2::date[], $3::text[], $4::bigint[])
                ON CONFLICT (site_id, day, bot) DO UPDATE SET fetches = t.fetches + EXCLUDED.fetches
                """,
                ct, Sql.TextArray(bots.Select(g => g.Key.Site)), Dates(bots.Select(g => g.Key.Day)), Sql.TextArray(bots.Select(g => g.Key.Bot)), Longs(bots.Select(g => g.Sum(r => r.Fetches))))
                .ConfigureAwait(false);
            var pages = counts.Fetches.OrderBy(r => r.Site, bytes).ThenBy(r => r.Day).ThenBy(r => r.Locale, bytes).ThenBy(r => r.Entry).ThenBy(r => r.Bot, bytes).ToList();
            await ExecuteAsync(
                """
                INSERT INTO statistics_bot_pages AS t (site_id, day, locale, entry_id, bot, fetches)
                SELECT * FROM unnest($1::text[], $2::date[], $3::text[], $4::uuid[], $5::text[], $6::bigint[])
                ON CONFLICT (site_id, day, locale, entry_id, bot) DO UPDATE SET fetches = t.fetches + EXCLUDED.fetches
                """,
                ct, Sql.TextArray(pages.Select(r => r.Site)), Dates(pages.Select(r => r.Day)), Sql.TextArray(pages.Select(r => r.Locale)), Sql.UuidArray(pages.Select(r => r.Entry)),
                Sql.TextArray(pages.Select(r => r.Bot)), Longs(pages.Select(r => r.Fetches))).ConfigureAwait(false);
            var latest = counts.Fetches.GroupBy(r => (r.Site, r.Locale, r.Entry, r.Bot))
                .OrderBy(g => g.Key.Site, bytes).ThenBy(g => g.Key.Locale, bytes).ThenBy(g => g.Key.Entry).ThenBy(g => g.Key.Bot, bytes).ToList();
            await ExecuteAsync(
                """
                INSERT INTO statistics_bot_latest AS t (site_id, locale, entry_id, bot, last_fetched)
                SELECT * FROM unnest($1::text[], $2::text[], $3::uuid[], $4::text[], $5::timestamptz[])
                ON CONFLICT (site_id, locale, entry_id, bot) DO UPDATE SET last_fetched = greatest(t.last_fetched, EXCLUDED.last_fetched)
                """,
                ct, Sql.TextArray(latest.Select(g => g.Key.Site)), Sql.TextArray(latest.Select(g => g.Key.Locale)), Sql.UuidArray(latest.Select(g => g.Key.Entry)),
                Sql.TextArray(latest.Select(g => g.Key.Bot)),
                new NpgsqlParameter { Value = latest.Select(g => g.Max(r => r.LastFetched).UtcDateTime).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz })
                .ConfigureAwait(false);
        }
    }

    public async ValueTask<StatisticsCollected> GetCollectedAsync(string site, CancellationToken ct)
    {
        // Each is one probe from an end of the key (statistics_missing's steps over the other kind's rows).
        static string End(string order, params string[] sources) =>
            $"(SELECT {(order == "ASC" ? "min" : "max")}(d) FROM ({string.Join(" UNION ALL ", sources.Select(s => $"(SELECT day AS d FROM {s} ORDER BY day {order} LIMIT 1)"))}) e)";
        string[] people = ["statistics_views WHERE site_id = $1", "statistics_missing WHERE site_id = $1 AND bot = ''"];
        string[] search = ["statistics_searches WHERE site_id = $1"];
        string[] bots = ["statistics_bots WHERE site_id = $1", "statistics_missing WHERE site_id = $1 AND bot <> ''"];
        return (await SingleAsync(
            $"SELECT {End("ASC", people)}, {End("DESC", people)}, {End("ASC", search)}, {End("DESC", search)}, {End("ASC", bots)}, {End("DESC", bots)}",
            r => new StatisticsCollected(DayOrNull(r, 0), DayOrNull(r, 1), DayOrNull(r, 2), DayOrNull(r, 3), DayOrNull(r, 4), DayOrNull(r, 5)), ct, Sql.Text(site)).ConfigureAwait(false))!;
    }

    public async ValueTask<IReadOnlyList<StatisticsViewDay>> GetViewDaysAsync(string site, StatisticsPeriod period, CancellationToken ct) =>
        await ListAsync(
            "SELECT day, sum(views)::bigint, sum(entrances)::bigint FROM statistics_views WHERE site_id = $1 AND day BETWEEN $2 AND $3 GROUP BY day ORDER BY day",
            r => new StatisticsViewDay(r.GetFieldValue<DateOnly>(0), r.GetInt64(1), r.GetInt64(2)), ct, Sql.Text(site), Date(period.From), Date(period.To)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsBotDay>> GetBotDaysAsync(string site, StatisticsPeriod period, CancellationToken ct) =>
        await ListAsync(
            "SELECT day, bot, fetches FROM statistics_bots WHERE site_id = $1 AND day BETWEEN $2 AND $3 ORDER BY day, bot",
            r => new StatisticsBotDay(r.GetFieldValue<DateOnly>(0), r.GetString(1), r.GetInt64(2)), ct, Sql.Text(site), Date(period.From), Date(period.To)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsReferrerTotal>> GetReferrersAsync(string site, StatisticsPeriod period, CancellationToken ct) =>
        await ListAsync(
            "SELECT host, sum(entrances)::bigint FROM statistics_referrers WHERE site_id = $1 AND day BETWEEN $2 AND $3 GROUP BY host",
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
                SELECT locale, term, sum(searches)::bigint AS searches, sum(without_results)::bigint AS without_results, sum(clicks)::bigint AS clicks,
                       (array_agg(results ORDER BY day DESC) FILTER (WHERE searches > 0))[1] AS results
                FROM statistics_searches
                WHERE site_id = $1 AND day BETWEEN $2 AND $3 AND ($4::text IS NULL OR locale = $4) AND ($5::text IS NULL OR term = $5) AND term <> '*'
                GROUP BY locale, term HAVING sum(searches) >= $6
            )
            SELECT locale, term, searches, without_results, clicks, results FROM s
            WHERE {filter} AND {After("searches", Key("term"), 7)}
            ORDER BY least(searches, $7) DESC, {Key("term")} LIMIT $10
            """,
            r => new StatisticsSearchTotal(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5)), ct,
            [Sql.Text(query.Site), Date(query.Period.From), Date(query.Period.To), Sql.Text(query.Locale), Sql.Text(query.Term), Sql.Long(query.AtLeast),
                .. Rank(query.CountedTo, query.After), Sql.Int(query.Limit)]).ConfigureAwait(false);
    }

    public async ValueTask<(long Hidden, long Other)> GetOtherSearchesAsync(string site, StatisticsPeriod period, string? locale, int atLeast, CancellationToken ct) =>
        (await ListAsync(
            """
            WITH s AS (SELECT term, sum(searches)::bigint AS n FROM statistics_searches
                       WHERE site_id = $1 AND day BETWEEN $2 AND $3 AND ($4::text IS NULL OR locale = $4) GROUP BY locale, term)
            SELECT coalesce(sum(n) FILTER (WHERE term <> '*' AND n < $5), 0)::bigint, coalesce(sum(n) FILTER (WHERE term = '*'), 0)::bigint FROM s
            """,
            r => (r.GetInt64(0), r.GetInt64(1)), ct, Sql.Text(site), Date(period.From), Date(period.To), Sql.Text(locale), Sql.Long(atLeast)).ConfigureAwait(false))[0];

    public async ValueTask<IReadOnlyList<StatisticsClickTotal>> GetClicksAsync(string site, StatisticsPeriod period, IReadOnlyCollection<(string Locale, string Term)> terms, int perTerm,
        CancellationToken ct) =>
        terms.Count == 0 ? [] : await ListAsync(
            """
            WITH c AS (
                SELECT t.locale, t.term, t.entry_id, sum(t.clicks)::bigint AS n
                FROM statistics_search_clicks t JOIN unnest($4::text[], $5::text[]) AS k(locale, term) ON k.locale = t.locale AND k.term = t.term
                WHERE t.site_id = $1 AND t.day BETWEEN $2 AND $3 GROUP BY t.locale, t.term, t.entry_id
            )
            SELECT locale, term, entry_id, n FROM (SELECT *, row_number() OVER (PARTITION BY locale, term ORDER BY n DESC, entry_id) AS i FROM c) r
            WHERE i <= $6 ORDER BY locale, term, i
            """,
            r => new StatisticsClickTotal(r.GetString(0), r.GetString(1), r.GetGuid(2), r.GetInt64(3)), ct, Sql.Text(site), Date(period.From), Date(period.To),
            Sql.TextArray(terms.Select(t => t.Locale)), Sql.TextArray(terms.Select(t => t.Term)), Sql.Int(perTerm)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsMissingTotal>> GetMissingAsync(StatisticsMissingQuery query, CancellationToken ct) =>
        await ListAsync(
            $"""
            WITH s AS (
                SELECT locale, path, sum(requests)::bigint AS requests FROM statistics_missing
                WHERE site_id = $1 AND day BETWEEN $2 AND $3 AND ($4::text IS NULL OR locale = $4) AND ($5::text IS NULL OR path = $5) AND path <> '*'
                  AND {(query.Bots is null ? "bot = '' AND $11::text[] IS NULL" : "bot <> '' AND ($11::text[] IS NULL OR bot = ANY($11))")}
                GROUP BY locale, path HAVING sum(requests) >= $6
            )
            SELECT locale, path, requests FROM s WHERE {After("requests", Key("path"), 7)}
            ORDER BY least(requests, $7) DESC, {Key("path")} LIMIT $10
            """,
            r => new StatisticsMissingTotal(r.GetString(0), r.GetString(1), r.GetInt64(2)), ct,
            [Sql.Text(query.Site), Date(query.Period.From), Date(query.Period.To), Sql.Text(query.Locale), Sql.Text(query.Path), Sql.Long(query.AtLeast),
                .. Rank(query.CountedTo, query.After), Sql.Int(query.Limit), query.Bots?.Names is { } names ? Sql.TextArray(names) : Sql.NullTextArray()]).ConfigureAwait(false);

    public async ValueTask<long> GetOtherMissingAsync(string site, StatisticsPeriod period, bool bots, CancellationToken ct) =>
        (await ListAsync(
            $"SELECT coalesce(sum(requests), 0)::bigint FROM statistics_missing WHERE site_id = $1 AND day BETWEEN $2 AND $3 AND path = '*' AND bot {(bots ? "<>" : "=")} ''",
            r => r.GetInt64(0), ct, Sql.Text(site), Date(period.From), Date(period.To)).ConfigureAwait(false))[0];

    public async ValueTask<IReadOnlyList<StatisticsMissingBot>> GetMissingBotsAsync(string site, StatisticsPeriod period, IReadOnlyCollection<(string Locale, string Path)> addresses,
        CancellationToken ct) =>
        addresses.Count == 0 ? [] : await ListAsync(
            """
            SELECT t.locale, t.path, t.bot, sum(t.requests)::bigint AS n
            FROM statistics_missing t JOIN unnest($4::text[], $5::text[]) AS k(locale, path) ON k.locale = t.locale AND k.path = t.path
            WHERE t.site_id = $1 AND t.day BETWEEN $2 AND $3 AND t.bot <> '' GROUP BY t.locale, t.path, t.bot ORDER BY n DESC, t.bot COLLATE "C"
            """,
            r => new StatisticsMissingBot(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3)), ct, Sql.Text(site), Date(period.From), Date(period.To),
            Sql.TextArray(addresses.Select(a => a.Locale)), Sql.TextArray(addresses.Select(a => a.Path))).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsPageTotal>> GetPagesAsync(StatisticsPageQuery query, CancellationToken ct)
    {
        var (count, table, bots) = query.FetchedBy is null ? ("views", "statistics_views", "$11::text[] IS NULL") : ("fetches", "statistics_bot_pages", "bot = ANY($11)");
        return await ListAsync(
            $"""
            WITH c AS (
                SELECT locale, entry_id, sum({count})::bigint AS n FROM {table}
                WHERE site_id = $1 AND day BETWEEN $2 AND $3 AND ($4::text IS NULL OR locale = $4) AND ($5::uuid IS NULL OR entry_id = $5) AND {bots}
                GROUP BY locale, entry_id HAVING sum({count}) >= $6
            ), p AS (
                SELECT c.*, {PublishedAt} AS published_at FROM c
                WHERE EXISTS (SELECT 1 FROM published_documents d WHERE d.entry_id = c.entry_id AND d.locale = c.locale AND (d.site_id = $1 OR d.site_id IS NULL))
            )
            SELECT p.entry_id, p.locale, p.n, p.published_at, l.bot, l.last_fetched
            FROM p LEFT JOIN LATERAL (SELECT bot, last_fetched FROM statistics_bot_latest b
                                      WHERE b.site_id = $1 AND b.locale = p.locale AND b.entry_id = p.entry_id AND b.bot = ANY($13)
                                      ORDER BY last_fetched DESC, bot COLLATE "C" LIMIT 1) l ON TRUE
            WHERE p.published_at < $12 AND {(query.FetchedBy is null ? "TRUE" : "l.last_fetched < p.published_at")}
              AND {After("p.n", "(p.locale || ':' || p.entry_id::text) COLLATE \"C\"", 7)}
            ORDER BY least(p.n, $7) DESC, (p.locale || ':' || p.entry_id::text) COLLATE "C" LIMIT $10
            """,
            r => new StatisticsPageTotal(r.GetGuid(0), r.GetString(1), r.GetInt64(2), r.GetTime(3), r.GetText(4), r.GetTimeOrNull(5)), ct,
            [Sql.Text(query.Site), Date(query.Period.From), Date(query.Period.To), Sql.Text(query.Page?.Locale), Sql.Uuid(query.Page?.Entry), Sql.Long(query.AtLeast),
                .. Rank(query.CountedTo, query.After), Sql.Int(query.Limit), query.FetchedBy is { } by ? Sql.TextArray(by) : Sql.NullTextArray(), Sql.Time(query.PublishedBefore),
                Sql.TextArray(query.Since)]).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<StatisticsAddress>> FindAddressesAsync(string site, IReadOnlyCollection<string> segments, IReadOnlyCollection<string> parents, int perParent,
        CancellationToken ct) =>
        segments.Count == 0 && parents.Count == 0 ? [] : await ListAsync(
            $"""
            WITH a AS MATERIALIZED (
                SELECT entry_id, locale, parent, substr(path, length(parent) + 1) AS segment
                FROM (SELECT r.*, rtrim(r.path, replace(r.path, '/', '')) AS parent FROM {RouteSql.Effective(Aronia.Query.ReadSource.Published)} r WHERE r.site_id = $1) p
                WHERE parent = ANY($3) OR substr(path, length(parent) + 1) = ANY($2)
            )
            SELECT DISTINCT entry_id, locale, parent, segment FROM (
                SELECT *, row_number() OVER (PARTITION BY locale, segment ORDER BY parent COLLATE "C") AS s,
                       row_number() OVER (PARTITION BY locale, parent ORDER BY segment COLLATE "C") AS p FROM a) n
            WHERE (segment = ANY($2) AND s <= 2) OR (parent = ANY($3) AND p <= $4)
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
            _ => ("statistics_dismissals", "site_id, finding", "dismissed_at < $1", false),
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
                SELECT {keys} FROM {name} t
                WHERE {past} OR (NOT (t.site_id = ANY($2)) AND NOT EXISTS (SELECT 1 FROM sites s WHERE s.id = t.site_id))
                  {(entry ? "OR NOT EXISTS (SELECT 1 FROM entries e WHERE e.id = t.entry_id)" : "")}
                LIMIT $3)
            """,
            ct, before, Sql.TextArray(retention.ServedSites), Sql.Int(batch)).ConfigureAwait(false);
    }

    /// <summary>The rows after one in the lists' order; parameters <paramref name="first"/> to <paramref name="first"/> + 2 are what counts count to, the row's count and its key.</summary>
    private static string After(string count, string key, int first) =>
        $"(${first + 2}::text IS NULL OR least({count}, ${first}) < ${first + 1} OR (least({count}, ${first}) = ${first + 1} AND {key} > ${first + 2}))";

    private static NpgsqlParameter[] Rank(long countedTo, StatisticsAfter? after) => [Sql.Long(countedTo), Sql.Long(after?.Count ?? 0), Sql.Text(after?.Key)];

    private static DateOnly? DayOrNull(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateOnly>(ordinal);

    private static NpgsqlParameter Date(DateOnly day) => new() { Value = day, NpgsqlDbType = NpgsqlDbType.Date };

    private static NpgsqlParameter Dates(IEnumerable<DateOnly> days) => new() { Value = days.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Date };

    private static NpgsqlParameter Longs(IEnumerable<long> values) => new() { Value = values.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint };
}
