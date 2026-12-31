using System.Globalization;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using Aronia.Query;

namespace Aronia.Postgres;

/// <summary>
/// Full-text search over Postgres (docs/spec/10-platform.md#search). A document's search vector is its title (weight A)
/// and its <c>[Searchable]</c> fields at their weights, read once in C# by <see cref="SearchTexts"/> and sent per weight;
/// the same expression builds <c>search_documents</c> (the indexer) and the vectors of a preview stack's drafted
/// documents, computed when read.
/// </summary>
internal static class SearchSql
{
    /// <summary>
    /// " AND" the reader is admitted by <paramref name="column"/>'s visibility (docs/spec/09-security.md#visibility-m20): a
    /// single name it unlocks, or every requirement of a combined one (<c>visibility_admits</c>, the same rule as
    /// <c>VisibilityRule.Admits</c>). <paramref name="seen"/> is a text[] parameter.
    /// </summary>
    public static string VisibilityFilter(string column, string seen) => $" AND ({column} = ANY({seen}) OR visibility_admits({column}, {seen}))";

    /// <summary>The most matches a search ranks (docs/spec/06-api.md#preview-stacks-batch-and-search).</summary>
    public const int MaxCandidates = SearchQuery.MaxRanked;

    private const string Simple = "'simple'::regconfig";

    /// <summary>
    /// The weighted search vector of text pieces sent from C#: <paramref name="alias"/> has columns <c>a</c>–<c>d</c>
    /// holding the text of each weight (empty or null when none). The title is passed at weight A with the other A text.
    /// </summary>
    public static string WeightedVector(string alias, string config) => $"""
        (setweight(to_tsvector({config}, coalesce({alias}.a, '')), 'A')
         || setweight(to_tsvector({config}, coalesce({alias}.b, '')), 'B')
         || setweight(to_tsvector({config}, coalesce({alias}.c, '')), 'C')
         || setweight(to_tsvector({config}, coalesce({alias}.d, '')), 'D'))
        """;

    /// <summary>The words of a document's title alone (<c>search_documents.title</c>), in its locale's configuration.</summary>
    public static string TitleVector(string document) => $"to_tsvector({Config($"{document}.locale")}, coalesce({document}.head -> 'sys' ->> 'title', ''))";

    /// <summary>The words of a document's title alone as written (<c>search_documents.title_words</c>), in the simple configuration.</summary>
    public static string TitleWordsVector(string document) =>
        $"setweight(to_tsvector('simple'::regconfig, coalesce({document}.head -> 'sys' ->> 'title', '')), 'A')";

    /// <summary>The options a Query API search snippet is made with (<c>ts_headline</c>).</summary>
    public static readonly string SnippetOptions = "StartSel=" + SearchSnippets.Start + ", StopSel=" + SearchSnippets.Stop + ", MaxWords=30, MinWords=12, MaxFragments=2, FragmentDelimiter=\" … \"";

    /// <summary>The options an <c>entries.search</c> snippet is made with.</summary>
    public static readonly string EntrySnippetOptions = "StartSel=" + SearchSnippets.Start + ", StopSel=" + SearchSnippets.Stop + ", MaxWords=24, MinWords=10, MaxFragments=2, FragmentDelimiter=\" … \"";

    /// <summary>Which side of a vector search's ranking a statement carries.</summary>
    public enum VectorRanking
    {
        /// <summary>The HNSW scan of the chunk limit, with a row saying whether it was short or crowded.</summary>
        Approximate,

        /// <summary>Every matching document ranked by its nearest matching chunk.</summary>
        Exact,
    }

    private sealed record NearestSql(string Cte, string Relation, string? Short, string? Crowded);

    /// <summary>
    /// The search page: documents of the source in the site and locale matching the query, best rank first, then id. A
    /// published document is matched through its search document (the GIN index); a stack's drafted ones by the weighted
    /// texts sent with the query (computed from them in C#).
    /// </summary>
    /// <param name="ranking">For a vector search, which side of its ranking this statement carries: the approximate
    /// HNSW scan (whose results always carry a final metadata row telling whether the scan came back short or crowded)
    /// or the exact ranking; null for a full-text search.</param>
    public static (string Sql, IReadOnlyList<NpgsqlParameter> Parameters) Compile(SearchQuery query, VectorRanking? ranking = null)
    {
        if (query.Mode == SearchMode.Fts ? ranking is not null : ranking is null)
        {
            throw new InvalidOperationException(query.Mode == SearchMode.Fts
                ? "A full-text search has no vector ranking."
                : "A vector search needs its vector ranking.");
        }
        var parameters = new List<NpgsqlParameter>();
        string Param(NpgsqlParameter p)
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        }
        var site = Param(Sql.Text(query.SiteId));
        var locale = Param(Sql.Text(query.Locale));
        var ts = TsQuery(query, locale, Param, source: "s.src", keptText: "k.text", keptWords: "k.words");
        var types = query.Types is { Count: > 0 } list ? " AND d.type IN (" + string.Join(", ", list.Select(t => "'" + t.Replace("'", "''", StringComparison.Ordinal) + "'")) + ")" : "";
        var visibility = query.Visibility is { } seen ? VisibilityFilter("d.visibility", Param(Sql.TextArray(seen))) : "";
        var candidates = Param(Sql.Int(MaxCandidates));
        var where = query.Where is null ? null : QuerySql.CompileWhere(query.Where, query.Source, query.SiteId, parameters);
        var fts = query.Mode == SearchMode.Semantic ? null : FullText(query, site, locale, ts, types, visibility, where, candidates);
        var vector = query.Mode == SearchMode.Fts || ranking is null ? null : Nearest(query, site, locale, types, visibility, where, Param, ranking.Value);
        var vectorRelation = vector?.Relation;
        // h: the ranked hits (entry_id, site_id, locale, type, visibility, doc, head, priority, rank).
        var fromBody = query.Mode switch
        {
            SearchMode.Fts => $"{fts}",
            SearchMode.Semantic => $"(SELECT v.entry_id, v.site_id, v.locale, v.type, v.visibility, v.doc, v.head, v.priority, (1 - v.distance)::real AS rank FROM {vectorRelation} v)",
            // Reciprocal rank fusion: each list's rank r (1 first) contributes 1 / (60 + r); a hit in one list only gets one term.
            _ => $"""
                (SELECT coalesce(f.entry_id, v.entry_id) AS entry_id, CASE WHEN f.entry_id IS NULL THEN v.site_id ELSE f.site_id END AS site_id,
                        coalesce(f.locale, v.locale) AS locale, coalesce(f.type, v.type) AS type, coalesce(f.visibility, v.visibility) AS visibility, coalesce(f.doc, v.doc) AS doc, coalesce(f.head, v.head) AS head, coalesce(f.priority, v.priority) AS priority,
                        (coalesce(1.0 / (60 + f.r), 0) + coalesce(1.0 / (60 + v.r), 0))::real AS rank
                 FROM (SELECT x.*, row_number() OVER (ORDER BY x.rank DESC, x.entry_id) AS r FROM {fts} x) f
                 FULL JOIN (SELECT y.*, row_number() OVER (ORDER BY y.distance, y.entry_id) AS r FROM {vectorRelation} y) v
                   ON f.entry_id = v.entry_id AND f.locale = v.locale AND coalesce(f.site_id, '') = coalesce(v.site_id, ''))
                """,
        };
        // A vector search's page and its count share the ranked list when it is materialized: counting never ranks twice.
        var materialized = query.Count && query.Mode != SearchMode.Fts;
        var withParts = new List<string>();
        if (vector is { Cte.Length: > 0 })
        {
            withParts.Add(vector.Cte);
        }
        if (materialized)
        {
            withParts.Add($"h AS MATERIALIZED ({fromBody})");
        }
        var with = withParts.Count > 0 ? $"WITH {string.Join(",\n", withParts)}\n" : "";
        var from = materialized ? "h" : $"{fromBody} h";
        var totalExpr = materialized ? "(SELECT count(*) FROM h)" : "NULL::bigint";
        var keyset = "true";
        if (query.After is { } after)
        {
            var rank = Param(new NpgsqlParameter { Value = after.Values[0] ?? "0", NpgsqlDbType = NpgsqlDbType.Text }) + "::real";
            var id = Param(Sql.Uuid(after.EntryId));
            keyset = $"(h.rank < {rank} OR (h.rank = {rank} AND h.entry_id > {id}))";
        }
        var limit = Param(Sql.Int(query.Limit + 1));
        var offsetSql = query.Offset > 0 ? $" OFFSET {query.Offset}" : "";
        var shortExpr = vector?.Short;
        var crowdedExpr = vector?.Crowded;
        var shortValue = shortExpr ?? "false";
        var crowdedValue = crowdedExpr ?? "false";
        if (!query.Snippet)
        {
            var cutDocument = DocumentCutSql.Text("h", "h.type", query.Cut, p => Param(p));
            if (vector is null)
            {
                return (with + $"SELECT h.entry_id, h.site_id, h.locale, h.type, h.visibility, {cutDocument}, h.rank::text FROM {from} WHERE {keyset} ORDER BY h.rank DESC, h.entry_id LIMIT {limit}{offsetSql}", parameters);
            }
            // A vector statement always returns its final metadata row (entry_id null): whether the HNSW scan was short or
            // crowded (false for the exact statement), and the ranked count when counted.
            return ($"""
                {with}SELECT u.entry_id, u.site_id, u.locale, u.type, u.visibility, u.doc, u.rank::text, u.approx_crowded, u.approx_short, u.total
                FROM (
                    (SELECT h.entry_id, h.site_id, h.locale, h.type, h.visibility, {cutDocument} AS doc, h.rank, {shortValue} AS approx_short, {crowdedValue} AS approx_crowded, NULL::bigint AS total, false AS is_meta
                     FROM {from} WHERE {keyset}
                     ORDER BY h.rank DESC, h.entry_id LIMIT {limit}{offsetSql})
                    UNION ALL
                    SELECT NULL::uuid, NULL::text, NULL::text, NULL::text, NULL::text, NULL::text AS doc, NULL::real, {shortValue}, {crowdedValue}, {totalExpr}, true
                ) u(entry_id, site_id, locale, type, visibility, doc, rank, approx_short, approx_crowded, total, is_meta)
                ORDER BY u.is_meta, u.rank DESC NULLS LAST, u.entry_id
                """, parameters);
        }
        // Snippets are excerpted for the page's hits only, after the limit, and not for the one that says there is another page.
        var shown = Param(Sql.Int(query.Limit));
        var options = Param(Sql.Text(SnippetOptions));
        var config = Config(locale);
        // The text a snippet is excerpted from is kept with the search document (Kept). A document without one there (a stack's
        // draft, or before the indexer has built it) is read in process and headlined in one later statement; the document sent
        // for that is cut to its searchable fields unless the returned document has them.
        var document = DocumentCutSql.Text("d", "d.type", query.Cut, p => Param(p));
        var snippetCut = query.Cut is null ? null : SnippetCut(query.Fields, query.Cut);
        // row_number() numbers the rows before OFFSET: a page's position is its number minus what it skipped.
        var position = query.Offset > 0 ? $"d.n - {query.Offset}" : "d.n";
        var snippetDocument = snippetCut is null ? "NULL" : $"CASE WHEN k.text IS NULL AND {position} <= {shown} THEN {DocumentCutSql.Text("d", "d.type", snippetCut, p => Param(p), nullForUnlisted: true)} END";
        // OFFSET 0 keeps the text a row of its own, made once per hit: without it the planner copies its expression into
        // each of its uses (the headline, the prefix's words, the tags), and unpacking or building it is much of the work.
        if (vector is null)
        {
            var sql = $"""
                SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, {document}, d.rank::text,
                       CASE WHEN s.src IS NULL THEN NULL ELSE ts_headline({config}, s.src, {ts.Headline}, {options}) END,
                       CASE WHEN k.text IS NOT NULL THEN k.tags ELSE NULL END,
                       {snippetDocument}, k.outline, CASE WHEN k.outline <> '{SnippetSource.NoOutline}' THEN k.text END,
                       ({position} <= {shown} AND k.text IS NULL)
                FROM (SELECT h.entry_id, h.site_id, h.locale, h.type, h.visibility, h.doc, h.head, h.priority, h.rank, row_number() OVER (ORDER BY h.rank DESC, h.entry_id) AS n
                      FROM {from} WHERE {keyset} ORDER BY h.rank DESC, h.entry_id LIMIT {limit}{offsetSql}) d
                LEFT JOIN LATERAL {Kept("d", Param(Sql.Text(SearchSections.Stamp(query.Fields))))} k ON d.priority = 0 AND {position} <= {shown}
                CROSS JOIN LATERAL (SELECT CASE WHEN {position} <= {shown} THEN k.text END AS src OFFSET 0) s
                ORDER BY d.rank DESC, d.entry_id
                """;
            return (with + sql, parameters);
        }
        return ($"""
            {with}SELECT u.entry_id, u.site_id, u.locale, u.type, u.visibility, u.doc, u.rank::text, u.headline, u.tags, u.snippet_document, u.outline, u.text, u.fallback, u.approx_crowded, u.approx_short, u.total
            FROM (
                (SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, {document} AS doc, d.rank,
                        CASE WHEN s.src IS NULL THEN NULL ELSE ts_headline({config}, s.src, {ts.Headline}, {options}) END AS headline,
                        CASE WHEN k.text IS NOT NULL THEN k.tags ELSE NULL END AS tags,
                        {snippetDocument} AS snippet_document,
                        k.outline,
                        CASE WHEN k.outline <> '{SnippetSource.NoOutline}' THEN k.text END AS text,
                        ({position} <= {shown} AND k.text IS NULL) AS fallback,
                        {shortValue} AS approx_short,
                        {crowdedValue} AS approx_crowded,
                        NULL::bigint AS total,
                        false AS is_meta,
                        d.n AS ord
                 FROM (SELECT h.entry_id, h.site_id, h.locale, h.type, h.visibility, h.doc, h.head, h.priority, h.rank, row_number() OVER (ORDER BY h.rank DESC, h.entry_id) AS n
                       FROM {from} WHERE {keyset} ORDER BY h.rank DESC, h.entry_id LIMIT {limit}{offsetSql}) d
                 LEFT JOIN LATERAL {Kept("d", Param(Sql.Text(SearchSections.Stamp(query.Fields))))} k ON d.priority = 0 AND {position} <= {shown}
                 CROSS JOIN LATERAL (SELECT CASE WHEN {position} <= {shown} THEN k.text END AS src OFFSET 0) s)
                UNION ALL
                SELECT NULL::uuid, NULL::text, NULL::text, NULL::text, NULL::text, NULL::text, NULL::real, NULL::text, NULL::text[], NULL::text, NULL::text, NULL::text, NULL::boolean, {shortValue}, {crowdedValue}, {totalExpr}, true, 0::bigint
            ) u(entry_id, site_id, locale, type, visibility, doc, rank, headline, tags, snippet_document, outline, text, fallback, approx_short, approx_crowded, total, is_meta, ord)
            ORDER BY u.is_meta, u.ord
            """, parameters);
    }

    /// <summary>
    /// How many matches a counted full-text search has, up to <see cref="SearchQuery.MaxRanked"/> + 1 (so 1 000 and more
    /// can be told apart): the same candidate select that ranks it, with one more match.
    /// </summary>
    public static (string Sql, IReadOnlyList<NpgsqlParameter> Parameters) CompileCount(SearchQuery query)
    {
        if (query.Mode != SearchMode.Fts)
        {
            throw new InvalidOperationException("A vector search counts the documents it ranked, not its matches.");
        }
        var parameters = new List<NpgsqlParameter>();
        string Param(NpgsqlParameter p)
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        }
        var site = Param(Sql.Text(query.SiteId));
        var locale = Param(Sql.Text(query.Locale));
        var ts = TsQuery(query, locale, Param, source: "s.src", keptText: "k.text", keptWords: "k.words");
        var types = query.Types is { Count: > 0 } list ? " AND d.type IN (" + string.Join(", ", list.Select(t => "'" + t.Replace("'", "''", StringComparison.Ordinal) + "'")) + ")" : "";
        var visibility = query.Visibility is { } seen ? VisibilityFilter("d.visibility", Param(Sql.TextArray(seen))) : "";
        var candidates = Param(Sql.Int(SearchQuery.MaxRanked + 1));
        var where = query.Where is null ? null : QuerySql.CompileWhere(query.Where, query.Source, query.SiteId, parameters);
        var matches = query.Source is PublishedSource && where is null
            ? CutFirstCandidates(query, site, locale, ts, types, visibility, candidates)
            : JoinedCandidates(query, site, locale, ts, types, visibility, where, candidates);
        return ($"SELECT count(*) FROM ({matches}) c", parameters);
    }

    /// <summary>
    /// The document cut for the types whose selection omits a top-level field holding searchable text (null when every
    /// such type already carries all of them): a fallback snippet is read in process from this document.
    /// </summary>
    private static DocumentFieldCut? SnippetCut(SearchRules fields, DocumentFieldCut cut)
    {
        Dictionary<string, IReadOnlyList<string>?>? map = null;
        foreach (var (type, kept) in cut.Types)
        {
            var roots = fields.RootKeys(type);
            if (kept is null || roots.Count == 0 || roots.All(k => kept.Contains(k, StringComparer.Ordinal)))
            {
                continue;
            }
            map ??= new Dictionary<string, IReadOnlyList<string>?>(StringComparer.Ordinal);
            map[type] = roots;
        }
        return map is null ? null : new DocumentFieldCut(map);
    }

    /// <summary>
    /// The text kept with the search document of a published document (<paramref name="row"/>: its <c>entry_id</c>, <c>locale</c> and
    /// <c>site_id</c>), <c>text</c>, <c>outline</c>, <c>tags</c> and <c>words</c> (as written), when it was made from the document as it is now (<c>snippet_etag</c>) by
    /// the searchable fields the reader goes by (<paramref name="stamp"/>, <see cref="SearchSections.Stamp"/>). The search
    /// document trails publishing; a snippet never does, so it can't show what an earlier version said to readers it had.
    /// </summary>
    public static string Kept(string row, string stamp) => $"""
        (SELECT sd.snippet_text AS text, sd.snippet_outline AS outline, sd.snippet_tags AS tags, sd.snippet_words AS words FROM search_documents sd
         JOIN published_documents pd ON pd.entry_id = sd.entry_id AND pd.locale = sd.locale AND pd.site_id IS NOT DISTINCT FROM sd.site_id AND pd.etag = sd.snippet_etag
         WHERE sd.entry_id = {row}.entry_id AND sd.locale = {row}.locale AND sd.site_id IS NOT DISTINCT FROM {row}.site_id AND sd.snippet_fields = {stamp})
        """;

    /// <summary>
    /// The tags a text-search configuration's parser reads in a text, in order (<c>ts_headline</c> gives each back as a space); only
    /// looked for where the text has a '&lt;'. The tag's token type is looked up once per text, in the FROM list: as a subquery in the
    /// WHERE it ran once per token.
    /// </summary>
    public static string Tags(string text, string config) => $"""
        CASE WHEN strpos({text}, '<') > 0 THEN (SELECT array_agg(t.token ORDER BY t.n)
            FROM pg_ts_config c
            CROSS JOIN LATERAL (SELECT y.tokid FROM ts_token_type(c.cfgparser) y WHERE y.alias = 'tag') tag
            CROSS JOIN LATERAL ts_parse(c.cfgparser, {text}) WITH ORDINALITY AS t(tokid, token, n)
            WHERE c.oid = {config} AND t.tokid = tag.tokid) END
        """;

    /// <summary>How much of a document's searchable text a snippet is excerpted from: the first characters, so a long document costs what a short one does.</summary>
    public const int SnippetSourceLength = SearchSections.SourceLength;

    /// <summary>
    /// The statement that excerpts fallback snippets for documents without a kept text: one row per supplied body, in
    /// order, with the same tsquery and (for sections) the tags the parser reads in the text.
    /// </summary>
    public static (string Sql, IReadOnlyList<NpgsqlParameter> Parameters) Headline(SearchQuery query, IReadOnlyList<string> bodies)
    {
        var parameters = new List<NpgsqlParameter>();
        string Param(NpgsqlParameter p)
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        }
        var locale = Param(Sql.Text(query.Locale));
        var config = Config(locale);
        var ts = TsQuery(query, locale, Param, source: "t.body", keptText: "NULL", keptWords: "NULL");
        var options = Param(Sql.Text(SnippetOptions));
        var texts = Param(Sql.TextArray(bodies));
        var sql = $"""
            SELECT t.n, ts_headline({config}, t.body, {ts.Headline}, {options}), {Tags("t.body", config)}
            FROM unnest({texts}) WITH ORDINALITY AS t(body, n)
            ORDER BY t.n
            """;
        return (sql, parameters);
    }

    /// <summary>The statement that excerpts fallback snippets for <c>entries.search</c> rows without a kept text, one row per supplied (locale, body).</summary>
    public static (string Sql, IReadOnlyList<NpgsqlParameter> Parameters) EntriesHeadline(string text, IReadOnlyList<(string Locale, string Body)> rows)
    {
        var parameters = new List<NpgsqlParameter>();
        string Param(NpgsqlParameter p)
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        }
        var query = Param(Sql.Text(text));
        var locales = Param(Sql.TextArray(rows.Select(r => r.Locale)));
        var bodies = Param(Sql.TextArray(rows.Select(r => r.Body)));
        var options = Param(Sql.Text(EntrySnippetOptions));
        var config = "coalesce((SELECT l.fts_config FROM locales l WHERE l.code = t.locale), 'simple'::regconfig)";
        var sql = $"""
            SELECT t.n, ts_headline({config}, t.body, websearch_to_tsquery({config}, {query}), {options})
            FROM unnest({locales}::text[], {bodies}::text[]) WITH ORDINALITY AS t(locale, body, n)
            ORDER BY t.n
            """;
        return (sql, parameters);
    }

    /// <summary>
    /// The query as SQL: what a document's vectors (<c>{v}</c>, its stems, and <c>{w}</c>, its words as written) must match,
    /// its rank, and the tsquery its snippet highlights (over the text <c>s.src</c>, kept as <c>k</c> or not).
    /// </summary>
    private sealed record Ts(string Where, string Rank, string Headline);

    /// <summary>
    /// The query in the locale's configuration, in web-search syntax. With <see cref="SearchQuery.Prefix"/>, the words before
    /// the last match the stems as before (unless they are only stop words), and the last word matches the words as
    /// written as a prefix; the rank adds the two. A snippet highlights the words before and the words of the text the
    /// last word begins, as the locale's configuration has them (so "usin" highlights "using"). The locale names the
    /// configuration once (a constant for the planner, so the GIN indexes apply). <paramref name="source"/> is the
    /// fallback text expression and <paramref name="keptText"/>/<paramref name="keptWords"/> the kept ones, or NULLs for
    /// a document whose text is built in process.
    /// </summary>
    private static Ts TsQuery(SearchQuery query, string locale, Func<NpgsqlParameter, string> param, string source, string keptText, string keptWords)
    {
        var config = Config(locale);
        if (query.Prefix is not { } prefix)
        {
            var tsquery = $"websearch_to_tsquery({config}, {param(Sql.Text(query.Text))})";
            return new Ts($"{{v}} @@ {tsquery}", $"ts_rank_cd({{v}}, {tsquery})", tsquery);
        }
        var starts = $"to_tsquery({Simple}, {param(Sql.Text(prefix.Prefix))})";
        // The text's words that begin with the last word (at most 32), kept with it where the text is kept, each quoted as a to_tsquery word. Stop words have no
        // stem to highlight in the locale's configuration: a prefix that begins only those ("th") marks nothing.
        var word = param(Sql.Text(prefix.Word));
        var begun = $"""
            coalesce((SELECT to_tsquery({config}, string_agg('''' || replace(replace(u.lexeme, '\', '\\'), '''', '''''') || '''', ' | '))
                      FROM (SELECT x.lexeme FROM unnest(CASE WHEN {keptText} IS NOT NULL THEN {keptWords} ELSE to_tsvector({Simple}, {source}) END) x WHERE starts_with(x.lexeme, lower({word})) LIMIT 32) u), {starts})
            """;
        if (prefix.Head.Length == 0)
        {
            return new Ts($"{{w}} @@ {starts}", $"ts_rank_cd({{w}}, {starts})", begun);
        }
        var head = $"websearch_to_tsquery({config}, {param(Sql.Text(prefix.Head))})";
        return new Ts(
            $"{{w}} @@ {starts} AND (numnode({head}) = 0 OR {{v}} @@ {head})",
            $"ts_rank_cd({{w}}, {starts}) + CASE WHEN numnode({head}) = 0 THEN 0 ELSE ts_rank_cd({{v}}, {head}) END",
            $"({head} && {begun})");
    }

    /// <summary>The text-search configuration of the query's locale (<c>simple</c> for a locale without one).</summary>
    public static string Config(string locale) => $"coalesce((SELECT l.fts_config FROM locales l WHERE l.code = {locale}), {Simple})";

    /// <summary>
    /// Full-text matches of the source in the site and locale, with their rank: the newest <see cref="MaxCandidates"/> the reader may
    /// see (ids are UUIDv7, so the order is creation time). Ranking reads every match's vector, so a word most documents contain
    /// would rank the whole site; the rest aren't returned.
    /// </summary>
    /// <remarks>
    /// Two statements choose the same candidates. <see cref="JoinedCandidates"/> joins every match with its document and then cuts, so
    /// Postgres may start from whichever side it thinks is smaller. <see cref="CutFirstCandidates"/> takes the matches newest first and looks
    /// them up only until the cut is full. A published search without <c>where</c> cuts first, with types or without. A <c>where</c>
    /// may admit a handful of documents that its field's index finds at once, so it is joined.
    /// </remarks>
    private static string FullText(SearchQuery query, string site, string locale, Ts ts, string types, string visibility, string? where, string candidates) =>
        query.Source is PublishedSource && where is null
            ? $"""
                (SELECT c.entry_id, c.site_id, c.locale, c.type, c.visibility, c.doc, c.head, c.priority, {Over(ts.Rank, "x.tsv", "x.words")} AS rank
                 FROM ({CutFirstCandidates(query, site, locale, ts, types, visibility, candidates)}) c
                 CROSS JOIN LATERAL (SELECT s.tsv, s.words FROM search_documents s WHERE s.ctid = c.at OFFSET 0) x)
                """
            : $"""
                (SELECT c.entry_id, c.site_id, c.locale, c.type, c.visibility, c.doc, c.head, c.priority, {Over(ts.Rank, "c.v", "c.w")} AS rank
                 FROM ({JoinedCandidates(query, site, locale, ts, types, visibility, where, candidates)}) c)
                """;

    /// <summary>
    /// The published matches in the order they are cut in, each looked up in the documents until <see cref="MaxCandidates"/> of
    /// them are of a type asked for and admit the reader. The document decides what counts, never the search document, which trails
    /// publishing: the search document's type only leaves matches out early (it follows a renamed type key in the same
    /// transaction), and the document's type is checked again. <c>OFFSET 0</c> keeps the matching, the lookup and the reading of the vectors apart. The matches are sorted by
    /// their keys and <c>ctid</c> alone, and the vectors of those kept are read afterwards: sorted with them, a word most documents
    /// have would write every one of their vectors to disk.
    /// </summary>
    private static string CutFirstCandidates(SearchQuery query, string site, string locale, Ts ts, string types, string visibility, string candidates) => $"""
        SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, d.doc, d.head, d.priority, m.at
        FROM (SELECT s.ctid AS at, s.entry_id, s.site_id, s.locale FROM search_documents s
              WHERE (s.site_id = {site} OR s.site_id IS NULL) AND s.locale = {locale}{types.Replace("d.type", "s.type", StringComparison.Ordinal)} AND {Over(ts.Where, "s.tsv", "s.words")}
              ORDER BY s.entry_id DESC OFFSET 0) m
        CROSS JOIN LATERAL (SELECT pd.*, 0::bigint AS priority FROM published_documents pd
              WHERE pd.entry_id = m.entry_id AND pd.locale = m.locale AND pd.site_id IS NOT DISTINCT FROM m.site_id OFFSET 0) d
        WHERE true{types}{visibility}
        ORDER BY m.entry_id DESC
        LIMIT {candidates}
        """;

    /// <summary>
    /// The matches joined with their documents, then cut. Published documents are matched through their search document; a preview
    /// stack's drafted documents through the vectors in <c>pg_temp.search_stack_matches</c> (built once per draft by
    /// <see cref="StackMatchBatch"/> and only for matches), and the published and draft matches are cut together. A drafted
    /// document that has no vector in the temp table is excluded explicitly, never matched as empty text.
    /// </summary>
    private static string JoinedCandidates(SearchQuery query, string site, string locale, Ts ts, string types, string visibility, string? where, string candidates)
    {
        var draftJoin = query.Source is StackSource
            ? """
              LEFT JOIN pg_temp.search_stack_matches m ON d.priority > 0 AND m.entry_id = d.entry_id AND m.locale = d.locale AND m.site_id IS NOT DISTINCT FROM d.site_id
              """
            : "";
        var draftGuard = query.Source is StackSource ? " AND (d.priority = 0 OR m.entry_id IS NOT NULL)" : "";
        var vector = query.Source is PublishedSource
            ? "s.tsv"
            : "(CASE WHEN d.priority = 0 THEN s.tsv ELSE m.v END)";
        var words = query.Prefix is null
            ? "NULL::tsvector"
            : query.Source is PublishedSource ? "s.words" : "(CASE WHEN d.priority = 0 THEN s.words ELSE m.w END)";
        var join = query.Source is PublishedSource ? "JOIN" : "LEFT JOIN";
        return $"""
            SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, d.doc, d.head, d.priority, {vector} AS v, {words} AS w
            FROM {QuerySql.Relation(query.Source)} d
            {join} search_documents s ON d.priority = 0 AND s.site_id IS NOT DISTINCT FROM d.site_id AND s.entry_id = d.entry_id AND s.locale = d.locale
            {draftJoin}
            WHERE (d.site_id = {site} OR d.site_id IS NULL) AND d.locale = {locale}{types}{visibility}{(where is null ? "" : " AND " + where)}{draftGuard} AND {Over(ts.Where, vector, words)}
            ORDER BY d.entry_id DESC
            LIMIT {candidates}
            """;
    }

    /// <summary>
    /// One batch of preview-stack drafts' matching texts (built by <see cref="StackMatchBatch"/>): the search vector and,
    /// for a prefix search, the words as written, are built once per draft in the materialised batch and only matches are
    /// inserted into the temp table the final search joins with an explicit check.
    /// </summary>
    public static (string Sql, IReadOnlyList<NpgsqlParameter> Parameters) StackMatchBatch(SearchQuery query, string textsJson)
    {
        var parameters = new List<NpgsqlParameter>();
        string Param(NpgsqlParameter p)
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        }
        var locale = Param(Sql.Text(query.Locale));
        var ts = TsQuery(query, locale, Param, source: "NULL", keptText: "NULL", keptWords: "NULL");
        var texts = Param(Sql.Jsonb(textsJson));
        var config = Config(locale);
        var words = query.Prefix is null ? "NULL::tsvector" : WeightedVector("st", "'simple'::regconfig");
        var sql = $"""
            WITH batch AS MATERIALIZED (
                SELECT st.site_id, st.entry_id, st.locale,
                       {WeightedVector("st", config)} AS v,
                       {words} AS w
                FROM jsonb_to_recordset({texts}) AS st(site_id text, entry_id uuid, locale text, a text, b text, c text, d text)
            )
            INSERT INTO pg_temp.search_stack_matches (site_id, entry_id, locale, v, w)
            SELECT b.site_id, b.entry_id, b.locale, b.v, b.w
            FROM batch b
            WHERE {Over(ts.Where, "b.v", "b.w")}
            RETURNING entry_id
            """;
        return (sql, parameters);
    }

    /// <summary>
    /// How many published documents in the stack's source match the search (up to <paramref name="limit"/>), with entry id
    /// at or above <paramref name="minimumEntryId"/> and the same reader/type/where filters the drafts use: the batching
    /// stops once this plus the draft matches has reached the candidate cap.
    /// </summary>
    public static (string Sql, IReadOnlyList<NpgsqlParameter> Parameters) StackPublishedMatchCount(SearchQuery query, StackSource stack, Guid minimumEntryId, int limit)
    {
        var parameters = new List<NpgsqlParameter>();
        string Param(NpgsqlParameter p)
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        }
        var site = Param(Sql.Text(query.SiteId));
        var locale = Param(Sql.Text(query.Locale));
        var ts = TsQuery(query, locale, Param, source: "s.tsv", keptText: "NULL", keptWords: "NULL");
        var types = query.Types is { Count: > 0 } list ? " AND d.type IN (" + string.Join(", ", list.Select(t => "'" + t.Replace("'", "''", StringComparison.Ordinal) + "'")) + ")" : "";
        var visibility = query.Visibility is { } seen ? VisibilityFilter("d.visibility", Param(Sql.TextArray(seen))) : "";
        var minimum = Param(Sql.Uuid(minimumEntryId));
        var cap = Param(Sql.Int(limit));
        var where = query.Where is null ? null : QuerySql.CompileWhere(query.Where, query.Source, query.SiteId, parameters);
        // Only the published rows no stack layer or stored version overlay replaces: reading them directly, instead of
        // through the stack's whole relation (whose draft branch would be walked for every batch), keeps this look-up small.
        var stored = stack.Overlay?.Stored is { } layer
            ? $"""
                 AND NOT EXISTS (SELECT 1 FROM overlay_documents v WHERE v.layer_id = {QuerySql.Layer(layer)} AND v.entry_id = d.entry_id AND v.locale = d.locale
                                 AND v.site_id IS NOT DISTINCT FROM d.site_id)
              """
            : "";
        var sql = $"""
            SELECT count(*) FROM (
                SELECT 1 FROM published_documents d
                JOIN search_documents s ON s.site_id IS NOT DISTINCT FROM d.site_id AND s.entry_id = d.entry_id AND s.locale = d.locale
                WHERE NOT EXISTS (SELECT 1 FROM draft_documents x WHERE x.layer_id = ANY({QuerySql.Layers(stack)}) AND x.entry_id = d.entry_id AND x.locale = d.locale
                                  AND x.site_id IS NOT DISTINCT FROM d.site_id){stored}
                  AND (d.site_id = {site} OR d.site_id IS NULL) AND d.locale = {locale}{types}{visibility}{(where is null ? "" : " AND " + where)}
                  AND d.entry_id >= {minimum} AND {Over(ts.Where, "s.tsv", "s.words")}
                LIMIT {cap}
            ) x
            """;
        return (sql, parameters);
    }

    private static string Over(string sql, string v, string w)
    {
        StringBuilder? replaced = null;
        var start = 0;
        for (var i = 0; i + 2 < sql.Length; i++)
        {
            if (sql[i] != '{')
            {
                continue;
            }
            var replacement = sql[i + 1] == 'v' && sql[i + 2] == '}' ? v
                : sql[i + 1] == 'w' && sql[i + 2] == '}' ? w
                : null;
            if (replacement is null)
            {
                continue;
            }
            replaced ??= new StringBuilder(sql.Length);
            replaced.Append(sql, start, i - start).Append(replacement);
            i += 2;
            start = i + 1;
        }
        return replaced is null ? sql : replaced.Append(sql, start, sql.Length - start).ToString();
    }

    /// <summary>
    /// The documents nearest the query's embedding (<c>Aronia.Search.Vector</c>'s <c>vector_chunks</c>): the nearest chunks
    /// in the site and locale the reader may see (the HNSW index, scanning on past chunks the filter drops), each document at its nearest
    /// chunk's cosine distance, and only documents the source still has as published (a stack's drafted documents and
    /// takedowns replace them; visibility is the document's own), at most the query's candidates.
    /// </summary>
    private static NearestSql Nearest(SearchQuery query, string site, string locale, string types, string visibility, string? where, Func<NpgsqlParameter, string> param,
        VectorRanking ranking)
    {
        var target = query.Vector ?? throw new InvalidOperationException("A vector search needs the query's embedding.");
        var ns = Ident(target.ExtensionSchema);
        var embedding = param(new NpgsqlParameter { Value = SearchVectors.Literal(target.Embedding), NpgsqlDbType = NpgsqlDbType.Text }) + $"::{ns}.vector";
        var distance = $"OPERATOR({ns}.<=>)";
        var chunkTypes = types.Replace("d.type", "k.type", StringComparison.Ordinal);
        // The reader's visibility in the nearest-chunk scan itself (each chunk carries its document's as indexed), so a
        // reader who sees few documents isn't left with the candidates others see; the document's own is checked again below.
        var chunkVisibility = visibility.Replace("d.visibility", "k.visibility", StringComparison.Ordinal);
        // A filter is part of choosing the candidates too: a chunk whose document is outside it takes no place in the
        // nearest scan or in the documents that reach the HNSW result. A stack's published documents a layer replaces
        // or takes down are left out there too, not after the HNSW scan has chosen its candidates. Without a where that
        // is only an anti-join on the layers' keys and a stored version overlay, so the planner keeps the HNSW index.
        var chunkWhere = where is not null
            ? $"""
                AND EXISTS (SELECT 1 FROM {QuerySql.Relation(query.Source)} d
                            WHERE d.entry_id = k.entry_id AND d.locale = k.locale AND d.site_id IS NOT DISTINCT FROM k.site_id
                              AND d.priority = 0 AND {where})
                """
            : query.Source is StackSource stack
                ? "\n" + $"AND NOT EXISTS (SELECT 1 FROM draft_documents x WHERE x.layer_id = ANY({QuerySql.Layers(stack)}) AND x.entry_id = k.entry_id AND x.locale = k.locale AND x.site_id IS NOT DISTINCT FROM k.site_id)"
                    + (stack.Overlay?.Stored is { } layer
                        ? $"\nAND NOT EXISTS (SELECT 1 FROM overlay_documents v WHERE v.layer_id = {QuerySql.Layer(layer)} AND v.entry_id = k.entry_id AND v.locale = k.locale AND v.site_id IS NOT DISTINCT FROM k.site_id)"
                        : "")
                : "";
        var documents = param(Sql.Int(target.Candidates));
        var narrowChunks = ranking == VectorRanking.Approximate ? param(Sql.Int(target.Candidates * 4)) : "";
        var scan = $"""
            SELECT k.site_id, k.entry_id, k.locale, k.embedding {distance} {embedding} AS distance
            FROM vector_chunks k
            WHERE k.locale = {locale} AND (k.site_id = {site} OR k.site_id IS NULL){chunkTypes}{chunkVisibility}{chunkWhere}
            """;
        string Relation(string nearest) => $"""
            (SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, d.doc, d.head, d.priority, n.distance
             FROM {nearest} n
             JOIN LATERAL (SELECT * FROM {QuerySql.Relation(query.Source)} d
                           WHERE d.entry_id = n.entry_id AND d.locale = n.locale AND d.site_id IS NOT DISTINCT FROM n.site_id) d ON d.priority = 0
             WHERE true{types}{visibility})
            """;
        if (ranking == VectorRanking.Approximate)
        {
            // The same first chunks as before are grouped. Only when a full scan grouped into fewer documents than
            // wanted does the statement look for one more matching chunk (conditional probe, never run when the 800
            // chunks already give 200 documents), so an ordinary search keeps its plan and work.
            var cte = $"""
                approx_chunks AS MATERIALIZED (
                    {scan}
                    ORDER BY k.embedding {distance} {embedding}
                    LIMIT {narrowChunks}
                ),
                approx_stats AS MATERIALIZED (
                    SELECT count(*) AS chunks FROM approx_chunks
                ),
                approx_docs AS MATERIALIZED (
                    SELECT c.site_id, c.entry_id, c.locale, min(c.distance) AS distance
                    FROM approx_chunks c
                    GROUP BY c.site_id, c.entry_id, c.locale
                    ORDER BY min(c.distance), c.entry_id
                    LIMIT {documents}
                ),
                approx_meta AS MATERIALIZED (
                    SELECT (SELECT chunks FROM approx_stats) < {narrowChunks} AS scan_short,
                           CASE WHEN (SELECT chunks FROM approx_stats) = {narrowChunks} AND (SELECT count(*) FROM approx_docs) < {documents}
                                THEN EXISTS (SELECT 1 FROM (
                                    {scan}
                                    ORDER BY k.embedding {distance} {embedding}
                                    OFFSET {narrowChunks} LIMIT 1) extra)
                                ELSE false END AS crowded
                )
                """;
            // A short scan, or a full scan whose chunks grouped into fewer documents than wanted while more matching
            // chunks exist, goes to the exact ranking: long documents with many near chunks must not crowd out the rest.
            return new(cte, Relation("approx_docs"), "(SELECT scan_short FROM approx_meta)", "(SELECT crowded FROM approx_meta)");
        }
        // Rank every document by its nearest matching chunk (one row per document) and take the wanted documents, not
        // a fixed number of chunks: a document with many near chunks must not crowd out the others. The exact statement
        // is bounded by its own deadline and by the statement timeout.
        var nearest = $"""
            (WITH exact AS MATERIALIZED (
                 SELECT m.site_id, m.entry_id, m.locale, min(m.distance) AS distance
                 FROM (
                     {scan}
                     OFFSET 0) m
                 GROUP BY m.site_id, m.entry_id, m.locale
                 ORDER BY min(m.distance), m.entry_id
                 LIMIT {documents}
             )
             SELECT site_id, entry_id, locale, distance FROM exact)
            """;
        return new("", Relation(nearest), null, null);
    }

    /// <summary>What a vector search runs first in its transaction: HNSW keeps scanning past chunks the filters drop (pgvector's iterative scans), with a wider candidate list.</summary>
    public const string VectorPrelude = "SET LOCAL hnsw.iterative_scan = relaxed_order; SET LOCAL hnsw.ef_search = 400";

    private static string Ident(string name) =>
        IsIdentifier(name) ? name : "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static bool IsIdentifier(string name)
    {
        if (name.Length == 0 || !(name[0] is >= 'a' and <= 'z' or '_'))
        {
            return false;
        }
        for (var i = 1; i < name.Length; i++)
        {
            if (!(name[i] is >= 'a' and <= 'z' or >= '0' and <= '9' or '_'))
            {
                return false;
            }
        }
        return true;
    }
}

/// <summary>pgvector's text form, shared with <c>Aronia.Search.Vector</c>, which stores the embeddings this searches.</summary>
public static class SearchVectors
{
    /// <summary>An embedding as pgvector's text form: <c>[0.1,0.2,…]</c>.</summary>
    public static string Literal(float[] embedding)
    {
        ArgumentNullException.ThrowIfNull(embedding);
        return "[" + string.Join(",", embedding.Select(v => float.IsFinite(v) ? v.ToString("R", CultureInfo.InvariantCulture) : throw new ArgumentException("An embedding holds a value that isn't finite."))) + "]";
    }
}
