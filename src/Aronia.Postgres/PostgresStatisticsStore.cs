using Npgsql;
using NpgsqlTypes;
using Aronia.Storage;

namespace Aronia.Postgres;

/// <summary>
/// The statistics module's totals on Postgres (docs/spec/10-platform.md#statistics). No foreign keys: a count never holds up a
/// change to content. <see cref="EnsureAsync"/> makes the tables; a later change of shape is an <c>ALTER TABLE … IF NOT EXISTS</c>
/// there. <c>SqliteStatisticsStore</c> answers the same: a change to one is a change to both.
/// </summary>
internal sealed class PostgresStatisticsStore(NpgsqlConnection connection, NpgsqlTransaction? transaction, PendingWrites writes)
    : PostgresStoreBase(connection, transaction, writes), IStatisticsStore
{
    /// <summary>A row's key as a list compares it: by its bytes, whatever the database's collation.</summary>
    private static string Key(string text) => $"(locale || ':' || {text}) COLLATE \"C\"";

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
            var sites = new string[rows.Count];
            var days = new DateOnly[rows.Count];
            var locales = new string[rows.Count];
            var entries = new Guid[rows.Count];
            var views = new long[rows.Count];
            var entrances = new long[rows.Count];
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                sites[i] = row.Site;
                days[i] = row.Day;
                locales[i] = row.Locale;
                entries[i] = row.Entry;
                views[i] = row.Views;
                entrances[i] = row.Entrances;
            }
            await ExecuteAsync(
                """
                INSERT INTO statistics_views AS t (site_id, day, locale, entry_id, views, entrances)
                SELECT * FROM unnest($1::text[], $2::date[], $3::text[], $4::uuid[], $5::bigint[], $6::bigint[])
                ON CONFLICT (site_id, day, locale, entry_id) DO UPDATE SET views = t.views + EXCLUDED.views, entrances = t.entrances + EXCLUDED.entrances
                """,
                ct, Sql.TextArray(sites), Dates(days), Sql.TextArray(locales), Sql.UuidArray(entries), Longs(views), Longs(entrances)).ConfigureAwait(false);
        }
        if (counts.Referrers.Count > 0)
        {
            var rows = counts.Referrers.OrderBy(r => r.Site, bytes).ThenBy(r => r.Day).ThenBy(r => r.Host, bytes).ToList();
            var sites = new string[rows.Count];
            var days = new DateOnly[rows.Count];
            var hosts = new string[rows.Count];
            var entrances = new long[rows.Count];
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                sites[i] = row.Site;
                days[i] = row.Day;
                hosts[i] = row.Host;
                entrances[i] = row.Entrances;
            }
            await ExecuteAsync(
                """
                INSERT INTO statistics_referrers AS t (site_id, day, host, entrances)
                SELECT * FROM unnest($1::text[], $2::date[], $3::text[], $4::bigint[])
                ON CONFLICT (site_id, day, host) DO UPDATE SET entrances = t.entrances + EXCLUDED.entrances
                """,
                ct, Sql.TextArray(sites), Dates(days), Sql.TextArray(hosts), Longs(entrances)).ConfigureAwait(false);
        }
        if (counts.Searches.Count > 0)
        {
            var rows = counts.Searches.OrderBy(r => r.Site, bytes).ThenBy(r => r.Day).ThenBy(r => r.Locale, bytes).ThenBy(r => r.Term, bytes).ToList();
            var sites = new string[rows.Count];
            var days = new DateOnly[rows.Count];
            var locales = new string[rows.Count];
            var terms = new string[rows.Count];
            var searches = new long[rows.Count];
            var withoutResults = new long[rows.Count];
            var clicks = new long[rows.Count];
            var results = new long[rows.Count];
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                sites[i] = row.Site;
                days[i] = row.Day;
                locales[i] = row.Locale;
                terms[i] = row.Term;
                searches[i] = row.Searches;
                withoutResults[i] = row.WithoutResults;
                clicks[i] = row.Clicks;
                results[i] = row.Results;
            }
            await ExecuteAsync(
                """
                INSERT INTO statistics_searches AS t (site_id, day, locale, term, searches, without_results, clicks, results)
                SELECT * FROM unnest($1::text[], $2::date[], $3::text[], $4::text[], $5::bigint[], $6::bigint[], $7::bigint[], $8::bigint[])
                ON CONFLICT (site_id, day, locale, term) DO UPDATE SET
                    searches = t.searches + EXCLUDED.searches, without_results = t.without_results + EXCLUDED.without_results, clicks = t.clicks + EXCLUDED.clicks,
                    results = CASE WHEN EXCLUDED.searches > 0 THEN EXCLUDED.results ELSE t.results END
                """,
                ct, Sql.TextArray(sites), Dates(days), Sql.TextArray(locales), Sql.TextArray(terms),
                Longs(searches), Longs(withoutResults), Longs(clicks), Longs(results)).ConfigureAwait(false);
        }
        if (counts.Clicks.Count > 0)
        {
            var rows = counts.Clicks.OrderBy(r => r.Site, bytes).ThenBy(r => r.Day).ThenBy(r => r.Locale, bytes).ThenBy(r => r.Term, bytes).ThenBy(r => r.Entry).ToList();
            var sites = new string[rows.Count];
            var days = new DateOnly[rows.Count];
            var locales = new string[rows.Count];
            var terms = new string[rows.Count];
            var entries = new Guid[rows.Count];
            var clicks = new long[rows.Count];
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                sites[i] = row.Site;
                days[i] = row.Day;
                locales[i] = row.Locale;
                terms[i] = row.Term;
                entries[i] = row.Entry;
                clicks[i] = row.Clicks;
            }
            await ExecuteAsync(
                """
                INSERT INTO statistics_search_clicks AS t (site_id, day, locale, term, entry_id, clicks)
                SELECT * FROM unnest($1::text[], $2::date[], $3::text[], $4::text[], $5::uuid[], $6::bigint[])
                ON CONFLICT (site_id, day, locale, term, entry_id) DO UPDATE SET clicks = t.clicks + EXCLUDED.clicks
                """,
                ct, Sql.TextArray(sites), Dates(days), Sql.TextArray(locales), Sql.TextArray(terms), Sql.UuidArray(entries), Longs(clicks)).ConfigureAwait(false);
        }
        if (counts.Missing.Count > 0)
        {
            var rows = counts.Missing.OrderBy(r => r.Site, bytes).ThenBy(r => r.Day).ThenBy(r => r.Locale, bytes).ThenBy(r => r.Path, bytes).ThenBy(r => r.Bot, bytes).ToList();
            var sites = new string[rows.Count];
            var days = new DateOnly[rows.Count];
            var locales = new string[rows.Count];
            var paths = new string[rows.Count];
            var bots = new string[rows.Count];
            var requests = new long[rows.Count];
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                sites[i] = row.Site;
                days[i] = row.Day;
                locales[i] = row.Locale;
                paths[i] = row.Path;
                bots[i] = row.Bot;
                requests[i] = row.Requests;
            }
            await ExecuteAsync(
                """
                INSERT INTO statistics_missing AS t (site_id, day, locale, path, bot, requests)
                SELECT * FROM unnest($1::text[], $2::date[], $3::text[], $4::text[], $5::text[], $6::bigint[])
                ON CONFLICT (site_id, day, locale, path, bot) DO UPDATE SET requests = t.requests + EXCLUDED.requests
                """,
                ct, Sql.TextArray(sites), Dates(days), Sql.TextArray(locales), Sql.TextArray(paths), Sql.TextArray(bots), Longs(requests)).ConfigureAwait(false);
        }
        if (counts.Fetches.Count > 0)
        {
            var bots = counts.Fetches.GroupBy(r => (r.Site, r.Day, r.Bot)).OrderBy(g => g.Key.Site, bytes).ThenBy(g => g.Key.Day).ThenBy(g => g.Key.Bot, bytes).ToList();
            var botSites = new string[bots.Count];
            var botDays = new DateOnly[bots.Count];
            var botNames = new string[bots.Count];
            var fetches = new long[bots.Count];
            for (var i = 0; i < bots.Count; i++)
            {
                var group = bots[i];
                botSites[i] = group.Key.Site;
                botDays[i] = group.Key.Day;
                botNames[i] = group.Key.Bot;
                fetches[i] = group.Sum(r => r.Fetches);
            }
            await ExecuteAsync(
                """
                INSERT INTO statistics_bots AS t (site_id, day, bot, fetches)
                SELECT * FROM unnest($1::text[], $2::date[], $3::text[], $4::bigint[])
                ON CONFLICT (site_id, day, bot) DO UPDATE SET fetches = t.fetches + EXCLUDED.fetches
                """,
                ct, Sql.TextArray(botSites), Dates(botDays), Sql.TextArray(botNames), Longs(fetches))
                .ConfigureAwait(false);
            var pages = counts.Fetches.OrderBy(r => r.Site, bytes).ThenBy(r => r.Day).ThenBy(r => r.Locale, bytes).ThenBy(r => r.Entry).ThenBy(r => r.Bot, bytes).ToList();
            var pageSites = new string[pages.Count];
            var pageDays = new DateOnly[pages.Count];
            var pageLocales = new string[pages.Count];
            var pageEntries = new Guid[pages.Count];
            var pageBots = new string[pages.Count];
            var pageFetches = new long[pages.Count];
            for (var i = 0; i < pages.Count; i++)
            {
                var row = pages[i];
                pageSites[i] = row.Site;
                pageDays[i] = row.Day;
                pageLocales[i] = row.Locale;
                pageEntries[i] = row.Entry;
                pageBots[i] = row.Bot;
                pageFetches[i] = row.Fetches;
            }
            await ExecuteAsync(
                """
                INSERT INTO statistics_bot_pages AS t (site_id, day, locale, entry_id, bot, fetches)
                SELECT * FROM unnest($1::text[], $2::date[], $3::text[], $4::uuid[], $5::text[], $6::bigint[])
                ON CONFLICT (site_id, day, locale, entry_id, bot) DO UPDATE SET fetches = t.fetches + EXCLUDED.fetches
                """,
                ct, Sql.TextArray(pageSites), Dates(pageDays), Sql.TextArray(pageLocales), Sql.UuidArray(pageEntries),
                Sql.TextArray(pageBots), Longs(pageFetches)).ConfigureAwait(false);
            var latest = counts.Fetches.GroupBy(r => (r.Site, r.Locale, r.Entry, r.Bot))
                .OrderBy(g => g.Key.Site, bytes).ThenBy(g => g.Key.Locale, bytes).ThenBy(g => g.Key.Entry).ThenBy(g => g.Key.Bot, bytes).ToList();
            var latestSites = new string[latest.Count];
            var latestLocales = new string[latest.Count];
            var latestEntries = new Guid[latest.Count];
            var latestBots = new string[latest.Count];
            var lastFetched = new DateTime[latest.Count];
            for (var i = 0; i < latest.Count; i++)
            {
                var group = latest[i];
                latestSites[i] = group.Key.Site;
                latestLocales[i] = group.Key.Locale;
                latestEntries[i] = group.Key.Entry;
                latestBots[i] = group.Key.Bot;
                lastFetched[i] = group.Max(r => r.LastFetched).UtcDateTime;
            }
            await ExecuteAsync(
                """
                INSERT INTO statistics_bot_latest AS t (site_id, locale, entry_id, bot, last_fetched)
                SELECT * FROM unnest($1::text[], $2::text[], $3::uuid[], $4::text[], $5::timestamptz[])
                ON CONFLICT (site_id, locale, entry_id, bot) DO UPDATE SET last_fetched = greatest(t.last_fetched, EXCLUDED.last_fetched)
                """,
                ct, Sql.TextArray(latestSites), Sql.TextArray(latestLocales), Sql.UuidArray(latestEntries), Sql.TextArray(latestBots),
                new NpgsqlParameter { Value = lastFetched, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz })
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
                WHERE site_id = $1 AND day BETWEEN $2 AND $3 AND ($4::text IS NULL OR locale = $4) AND ($5::text[] IS NULL OR path = ANY($5)) AND path <> '*'
                  AND {(query.Bots is null ? "bot = '' AND $11::text[] IS NULL" : "bot <> '' AND ($11::text[] IS NULL OR bot = ANY($11))")}
                GROUP BY locale, path HAVING sum(requests) >= $6
            )
            SELECT locale, path, requests FROM s WHERE {After("requests", Key("path"), 7)}
            ORDER BY least(requests, $7) DESC, {Key("path")} LIMIT $10
            """,
            r => new StatisticsMissingTotal(r.GetString(0), r.GetString(1), r.GetInt64(2)), ct,
            [Sql.Text(query.Site), Date(query.Period.From), Date(query.Period.To), Sql.Text(query.Locale), query.Paths is { } paths ? Sql.TextArray(paths) : Sql.NullTextArray(), Sql.Long(query.AtLeast),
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
                SELECT c.*, d.published_at FROM c
                CROSS JOIN LATERAL (SELECT max(d.published_at) AS published_at FROM published_documents d
                                    WHERE d.entry_id = c.entry_id AND d.locale = c.locale AND (d.site_id = $1 OR d.site_id IS NULL)) d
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

    public async ValueTask<StatisticsPageList> ListPagesAsync(StatisticsPageListQuery query, CancellationToken ct)
    {
        var filters = Enum.GetValues<StatisticsPageFilter>();
        var counts = query.Counts ? string.Join(", ", filters.Select(f => $"count(*) FILTER (WHERE {query.Condition(f, "$10", "$11")})")) + " FROM p" : string.Join(", ", filters.Select(_ => "0::bigint"));
        var rank = query.ByFetches ? "fetches" : "views";
        var searched = query.Counts || query.Filter is StatisticsPageFilter.ChangedSinceAiSearch or StatisticsPageFilter.NeverFetchedByAiSearch;
        // Titles are looked up only for the rows the answer can have: those with as high a count as the last of it, and those with the cursor row's.
        // A type without variants has its title with what its locales share. The row a cursor names is found again by its key, so the cursor tells nobody its title.
        static string Title(string entry, string locale, string type) =>
            $"SELECT t.title_key FROM entry_find_keys t WHERE t.entry_id = {entry} AND NOT t.shared AND t.locale = CASE WHEN {type} = ANY($3) THEN {locale} ELSE '' END";
        var rows = await ListAsync(
            $"""
            WITH v AS MATERIALIZED (
                SELECT entry_id, locale, coalesce(sum(views) FILTER (WHERE day >= $6), 0)::bigint AS views, coalesce(sum(views) FILTER (WHERE day >= $6 AND day < $7), 0)::bigint AS views_whole,
                       coalesce(sum(views) FILTER (WHERE day < $6), 0)::bigint AS views_before
                FROM statistics_views WHERE site_id = $1 AND day BETWEEN $5 AND $7 AND ($4::text IS NULL OR locale = $4) GROUP BY entry_id, locale
            ), f AS MATERIALIZED (
                SELECT entry_id, locale, coalesce(sum(fetches) FILTER (WHERE day >= $6), 0)::bigint AS fetches, coalesce(sum(fetches) FILTER (WHERE day >= $6 AND day < $7), 0)::bigint AS fetches_whole,
                       coalesce(sum(fetches) FILTER (WHERE day < $6), 0)::bigint AS fetches_before
                FROM statistics_bot_pages WHERE site_id = $1 AND day BETWEEN {(query.FetchesCompare ? "$5" : "$6")} AND $7 AND ($4::text IS NULL OR locale = $4) AND bot = ANY($8) GROUP BY entry_id, locale
            ), l AS MATERIALIZED (
                SELECT entry_id, locale, max(last_fetched) AS last_fetched FROM statistics_bot_latest WHERE site_id = $1 AND ($4::text IS NULL OR locale = $4) AND bot = ANY($9) GROUP BY entry_id, locale {(searched ? "" : "LIMIT 0")}
            ), p AS MATERIALIZED (
                SELECT d.entry_id, d.locale, d.type, d.published_at, coalesce(v.views, 0) AS views, coalesce(v.views_whole, 0) AS views_whole, coalesce(v.views_before, 0) AS views_before,
                       coalesce(f.fetches, 0) AS fetches, coalesce(f.fetches_whole, 0) AS fetches_whole, coalesce(f.fetches_before, 0) AS fetches_before, l.last_fetched
                FROM published_documents d
                LEFT JOIN v ON v.entry_id = d.entry_id AND v.locale = d.locale LEFT JOIN f ON f.entry_id = d.entry_id AND f.locale = d.locale LEFT JOIN l ON l.entry_id = d.entry_id AND l.locale = d.locale
                WHERE d.site_id = $1 AND d.type = ANY($2) AND ($4::text IS NULL OR d.locale = $4)
            ), c AS (SELECT {counts}),
            a AS MATERIALIZED (
                SELECT ({Title("e.id", "$13", "e.type")}) AS title_key FROM (SELECT 1) one LEFT JOIN entries e ON e.id = $14
            ), t AS MATERIALIZED (
                SELECT coalesce(min(n), 0) AS least FROM (
                    SELECT {rank} AS n FROM p WHERE {query.Condition(query.Filter, "$10", "$11")} AND ($14::uuid IS NULL OR {rank} < $12) ORDER BY {rank} DESC LIMIT $15) n
            ), r AS (
                SELECT p.*, k.title_key FROM p LEFT JOIN entry_find_keys k ON k.entry_id = p.entry_id AND NOT k.shared AND k.locale = CASE WHEN p.type = ANY($3) THEN p.locale ELSE '' END
                WHERE {query.Condition(query.Filter, "$10", "$11")} AND ((p.{rank} >= (SELECT least FROM t) AND ($14::uuid IS NULL OR p.{rank} < $12)) OR ($14::uuid IS NOT NULL AND p.{rank} = $12))
            ), s AS (
                SELECT r.*, row_number() OVER (ORDER BY {rank} DESC, title_key IS NULL, title_key, entry_id, locale COLLATE "C") AS i FROM r
                WHERE $14::uuid IS NULL OR {rank} < $12 OR (title_key IS NULL, coalesce(title_key, ''), entry_id, locale COLLATE "C") > (SELECT a.title_key IS NULL, coalesce(a.title_key, ''), $14, $13 COLLATE "C" FROM a)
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
            "SELECT entry_id, locale, day, views, entrances FROM statistics_views WHERE entry_id = ANY($2) AND day BETWEEN $3 AND $4 AND site_id = $1",
            r => new StatisticsEntryViews(r.GetGuid(0), r.GetString(1), r.GetFieldValue<DateOnly>(2), r.GetInt64(3), r.GetInt64(4)), ct,
            Sql.Text(site), Sql.UuidArray(entries), Date(period.From), Date(period.To)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsEntryFetches>> GetEntryFetchesAsync(string site, Guid entry, StatisticsPeriod period, CancellationToken ct) =>
        await ListAsync(
            "SELECT locale, day, bot, fetches FROM statistics_bot_pages WHERE entry_id = $2 AND day BETWEEN $3 AND $4 AND site_id = $1",
            r => new StatisticsEntryFetches(r.GetString(0), r.GetFieldValue<DateOnly>(1), r.GetString(2), r.GetInt64(3)), ct,
            Sql.Text(site), Sql.Uuid(entry), Date(period.From), Date(period.To)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsLatestFetch>> GetLatestFetchesAsync(string site, IReadOnlyCollection<Guid> entries, IReadOnlyCollection<string> locales, CancellationToken ct) =>
        entries.Count == 0 ? [] : await ListAsync(
            "SELECT entry_id, locale, bot, last_fetched FROM statistics_bot_latest WHERE site_id = $1 AND locale = ANY($3) AND entry_id = ANY($2)",
            r => new StatisticsLatestFetch(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetTime(3)), ct, Sql.Text(site), Sql.UuidArray(entries), Sql.TextArray(locales)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StatisticsClickTotal>> GetEntryTermsAsync(string site, Guid entry, IReadOnlyCollection<string> locales, StatisticsPeriod period, int atLeast, int limit,
        CancellationToken ct) =>
        await ListAsync(
            """
            WITH c AS (
                SELECT locale, term, sum(clicks)::bigint AS n FROM statistics_search_clicks
                WHERE entry_id = $2 AND day BETWEEN $4 AND $5 AND site_id = $1 AND locale = ANY($3) GROUP BY locale, term
            )
            SELECT c.locale, c.term, c.n FROM c
            WHERE (SELECT sum(s.searches) FROM statistics_searches s WHERE s.site_id = $1 AND s.day BETWEEN $4 AND $5 AND s.locale = c.locale AND s.term = c.term) >= $6
            ORDER BY c.n DESC, (c.locale || ':' || c.term) COLLATE "C" LIMIT $7
            """,
            r => new StatisticsClickTotal(r.GetString(0), r.GetString(1), entry, r.GetInt64(2)), ct, Sql.Text(site), Sql.Uuid(entry), Sql.TextArray(locales), Date(period.From), Date(period.To),
            Sql.Long(atLeast), Sql.Int(limit)).ConfigureAwait(false);

    /// <summary>The row a page of <see cref="ListPagesAsync"/> starts after: its count, locale and entry.</summary>
    private static NpgsqlParameter[] At(StatisticsAfter? after)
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
                SELECT {keys} FROM {name} t
                WHERE {past} OR (NOT (t.site_id = ANY($2)) AND NOT EXISTS (SELECT 1 FROM sites s WHERE s.id = t.site_id))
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
        (split_part(t.finding, ':', 1) IN ('searchWithoutResults', 'searchFewClicks') AND NOT EXISTS (
            SELECT 1 FROM statistics_searches s WHERE s.site_id = t.site_id AND s.locale = split_part(t.finding, ':', 2)
                AND s.term = substr(t.finding, length(split_part(t.finding, ':', 1)) + length(split_part(t.finding, ':', 2)) + 3))
         OR split_part(t.finding, ':', 1) IN ('missingPage', 'missingForAi') AND NOT EXISTS (
            SELECT 1 FROM statistics_missing m WHERE m.site_id = t.site_id AND m.locale = split_part(t.finding, ':', 2)
                AND m.path = substr(t.finding, length(split_part(t.finding, ':', 1)) + length(split_part(t.finding, ':', 2)) + 3)))
        """;

    /// <summary>The rows after one in the lists' order; parameters <paramref name="first"/> to <paramref name="first"/> + 2 are what counts count to, the row's count and its key.</summary>
    private static string After(string count, string key, int first) =>
        $"(${first + 2}::text IS NULL OR least({count}, ${first}) < ${first + 1} OR (least({count}, ${first}) = ${first + 1} AND {key} > ${first + 2}))";

    private static NpgsqlParameter[] Rank(long countedTo, StatisticsAfter? after) => [Sql.Long(countedTo), Sql.Long(after?.Count ?? 0), Sql.Text(after?.Key)];

    private static DateOnly? DayOrNull(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateOnly>(ordinal);

    private static NpgsqlParameter Date(DateOnly day) => new() { Value = day, NpgsqlDbType = NpgsqlDbType.Date };

    private static NpgsqlParameter Dates(DateOnly[] days) => new() { Value = days, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Date };

    private static NpgsqlParameter Longs(long[] values) => new() { Value = values, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint };
}
