using System.Globalization;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using Aronia.Query;

namespace Aronia.Postgres;

/// <summary>
/// Full-text search over Postgres (docs/spec/10-platform.md#search). A document's search vector is its title (weight A)
/// and its <c>[Searchable]</c> fields at their weights, in its locale's text-search configuration
/// (<c>locales.fts_config</c>); rich text contributes its text nodes. The same expression builds <c>search_documents</c>
/// (the indexer) and the vectors of a preview stack's drafted documents, computed when read.
/// </summary>
internal static class SearchSql
{
    /// <summary>
    /// " AND" the reader is admitted by <paramref name="column"/>'s visibility (docs/spec/09-security.md#visibility): a
    /// single name it unlocks, or every requirement of a combined one (<c>visibility_admits</c>, the same rule as
    /// <c>VisibilityRule.Admits</c>). <paramref name="seen"/> is a text[] parameter.
    /// </summary>
    public static string VisibilityFilter(string column, string seen) => $" AND ({column} = ANY({seen}) OR visibility_admits({column}, {seen}))";

    /// <summary>The most matches a search ranks (docs/spec/06-api.md#search).</summary>
    public const int MaxCandidates = 1000;

    /// <summary>The search vector of the document <c>d</c>: per type, the title and the type's searchable fields.</summary>
    public static string Vector(IReadOnlyDictionary<string, IReadOnlyList<SearchField>> fields)
    {
        var config = QuerySql.LocaleConfig;
        string Weighted(string text, string weight) => $"setweight(to_tsvector({config}, coalesce({text}, '')), '{weight}')";
        var title = Weighted("d.doc -> 'sys' ->> 'title'", "A");
        var cases = new StringBuilder();
        foreach (var (type, list) in fields.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (list.Count == 0)
            {
                continue;
            }
            cases.Append(" WHEN '").Append(type.Replace("'", "''", StringComparison.Ordinal)).Append("' THEN ").Append(title);
            foreach (var field in list)
            {
                var key = field.Key.Replace("'", "''", StringComparison.Ordinal);
                var text = field.RichText
                    ? $"(SELECT string_agg(t #>> '{{}}', ' ') FROM jsonb_path_query(d.doc -> 'fields' -> '{key}', 'strict $.** ? (@.type == \"text\").text') AS t)"
                    : $"(d.doc -> 'fields' ->> '{key}')";
                cases.Append(" || ").Append(Weighted(text, field.Weight));
            }
        }
        return cases.Length == 0 ? title : $"(CASE d.type{cases} ELSE {title} END)";
    }

    /// <summary>
    /// The search page: documents of the source in the site and locale matching the query, best rank first, then id. A
    /// published document is matched through its search document (the GIN index); a stack's drafted ones by the vector
    /// computed from them.
    /// </summary>
    public static (string Sql, IReadOnlyList<NpgsqlParameter> Parameters) Compile(SearchQuery query)
    {
        var parameters = new List<NpgsqlParameter>();
        string Param(NpgsqlParameter p)
        {
            parameters.Add(p);
            return "$" + parameters.Count.ToString(CultureInfo.InvariantCulture);
        }
        var site = Param(Sql.Text(query.SiteId));
        var locale = Param(Sql.Text(query.Locale));
        var tsquery = TsQuery(query, locale, Param);
        var types = query.Types is { Count: > 0 } list ? " AND d.type IN (" + string.Join(", ", list.Select(t => "'" + t.Replace("'", "''", StringComparison.Ordinal) + "'")) + ")" : "";
        var visibility = query.Visibility is { } seen ? VisibilityFilter("d.visibility", Param(Sql.TextArray(seen))) : "";
        var candidates = Param(Sql.Int(MaxCandidates));
        var fts = query.Mode == SearchMode.Semantic ? null : FullText(query, site, locale, tsquery, types, visibility, candidates);
        var vector = query.Mode == SearchMode.Fts ? null : Nearest(query, site, locale, types, visibility, Param);
        // h: the ranked hits (entry_id, site_id, locale, type, visibility, doc, rank).
        var from = query.Mode switch
        {
            SearchMode.Fts => $"{fts} h",
            SearchMode.Semantic => $"(SELECT v.entry_id, v.site_id, v.locale, v.type, v.visibility, v.doc, (1 - v.distance)::real AS rank FROM {vector} v) h",
            // Reciprocal rank fusion: each list's rank r (1 first) contributes 1 / (60 + r); a hit in one list only gets one term.
            _ => $"""
                (SELECT coalesce(f.entry_id, v.entry_id) AS entry_id, CASE WHEN f.entry_id IS NULL THEN v.site_id ELSE f.site_id END AS site_id,
                        coalesce(f.locale, v.locale) AS locale, coalesce(f.type, v.type) AS type, coalesce(f.visibility, v.visibility) AS visibility, coalesce(f.doc, v.doc) AS doc,
                        (coalesce(1.0 / (60 + f.r), 0) + coalesce(1.0 / (60 + v.r), 0))::real AS rank
                 FROM (SELECT x.*, row_number() OVER (ORDER BY x.rank DESC, x.entry_id) AS r FROM {fts} x) f
                 FULL JOIN (SELECT y.*, row_number() OVER (ORDER BY y.distance, y.entry_id) AS r FROM {vector} y) v
                   ON f.entry_id = v.entry_id AND f.locale = v.locale AND coalesce(f.site_id, '') = coalesce(v.site_id, '')) h
                """,
        };
        var keyset = "true";
        if (query.After is { } after)
        {
            var rank = Param(new NpgsqlParameter { Value = after.Values[0] ?? "0", NpgsqlDbType = NpgsqlDbType.Text }) + "::real";
            var id = Param(Sql.Uuid(after.EntryId));
            keyset = $"(h.rank < {rank} OR (h.rank = {rank} AND h.entry_id > {id}))";
        }
        var limit = Param(Sql.Int(query.Limit + 1));
        if (!query.Snippet)
        {
            return ($"SELECT h.entry_id, h.site_id, h.locale, h.type, h.visibility, h.doc::text, h.rank::text FROM {from} WHERE {keyset} ORDER BY h.rank DESC, h.entry_id LIMIT {limit}", parameters);
        }
        // Snippets are excerpted from the page's hits only, after the limit.
        var options = Param(Sql.Text($"StartSel={SearchSnippets.Start}, StopSel={SearchSnippets.Stop}, MaxWords=30, MinWords=12, MaxFragments=2, FragmentDelimiter=\" … \""));
        var marks = Param(Sql.Text(new string([SearchSnippets.Start, SearchSnippets.Stop])));
        var headline = $"ts_headline(coalesce((SELECT l.fts_config FROM locales l WHERE l.code = {locale}), 'simple'::regconfig), " +
            $"translate(left({SnippetText(query.Fields)}, {SnippetSourceLength}), {marks}, ''), {tsquery}, {options})";
        var sql = $"""
            SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, d.doc::text, d.rank::text, {headline}
            FROM (SELECT h.entry_id, h.site_id, h.locale, h.type, h.visibility, h.doc, h.rank FROM {from} WHERE {keyset} ORDER BY h.rank DESC, h.entry_id LIMIT {limit}) d
            ORDER BY d.rank DESC, d.entry_id
            """;
        return (sql, parameters);
    }

    /// <summary>How much of a document's searchable text a snippet is excerpted from: the first characters, so a long document costs what a short one does.</summary>
    public const int SnippetSourceLength = 20_000;

    /// <summary>
    /// The text a snippet of the document <c>d</c> is excerpted from: its type's searchable fields in order (rich text as
    /// its text blocks, a block's text nodes joined as written, blocks by a space), or its title when they are empty.
    /// </summary>
    public static string SnippetText(IReadOnlyDictionary<string, IReadOnlyList<SearchField>> fields)
    {
        const string title = "coalesce(d.doc -> 'sys' ->> 'title', '')";
        var cases = new StringBuilder();
        foreach (var (type, list) in fields.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (list.Count == 0)
            {
                continue;
            }
            var parts = list.Select(field =>
            {
                var key = field.Key.Replace("'", "''", StringComparison.Ordinal);
                return field.RichText
                    ? $"""
                      (SELECT string_agg((SELECT string_agg(CASE x.node ->> 'type' WHEN 'text' THEN x.node ->> 'text' WHEN 'hardBreak' THEN ' ' END, '' ORDER BY x.n)
                                          FROM jsonb_array_elements(b.node -> 'content') WITH ORDINALITY AS x(node, n)), ' ' ORDER BY b.n)
                       FROM jsonb_path_query(d.doc -> 'fields' -> '{key}', 'strict $.** ? (exists(@.content[*] ? (@.type == "text")))') WITH ORDINALITY AS b(node, n))
                      """
                    : $"(d.doc -> 'fields' ->> '{key}')";
            });
            cases.Append(" WHEN '").Append(type.Replace("'", "''", StringComparison.Ordinal)).Append("' THEN coalesce(nullif(concat_ws(' ', ")
                .Append(string.Join(", ", parts)).Append("), ''), ").Append(title).Append(')');
        }
        return cases.Length == 0 ? title : $"(CASE d.type{cases} ELSE {title} END)";
    }

    /// <summary>
    /// The query as a tsquery in the locale's configuration: web-search syntax, and with <see cref="SearchQuery.Prefix"/>
    /// the last word as its own tsquery joined with AND: the word as a prefix in the <c>simple</c> configuration (no stop
    /// words), or in the locale's its stem as a prefix or a shortening as a whole word. The locale names the configuration
    /// once (a constant for the planner, so the GIN index applies).
    /// </summary>
    private static string TsQuery(SearchQuery query, string locale, Func<NpgsqlParameter, string> param)
    {
        var config = $"coalesce((SELECT l.fts_config FROM locales l WHERE l.code = {locale}), 'simple'::regconfig)";
        if (query.Prefix is not { } prefix)
        {
            return $"websearch_to_tsquery({config}, {param(Sql.Text(query.Text))})";
        }
        var last = $"(to_tsquery('simple'::regconfig, {param(Sql.Text(prefix.Prefix))}) || to_tsquery({config}, {param(Sql.Text(prefix.Last))}))";
        return prefix.Head.Length == 0 ? last : $"(websearch_to_tsquery({config}, {param(Sql.Text(prefix.Head))}) && {last})";
    }

    /// <summary>
    /// Full-text matches of the source in the site and locale, with their rank. A published document is matched through
    /// its search document (the GIN index); a stack's drafted ones by the vector computed from them.
    /// </summary>
    private static string FullText(SearchQuery query, string site, string locale, string tsquery, string types, string visibility, string candidates)
    {
        var vector = query.Source is PublishedSource
            ? "s.tsv"
            : $"(CASE WHEN d.priority = 0 THEN s.tsv ELSE {Vector(query.Fields)} END)";
        var join = query.Source is PublishedSource ? "JOIN" : "LEFT JOIN";
        // Ranking reads every match's vector, so a word most documents contain would rank the whole site: the newest
        // MaxCandidates matches (ids are UUIDv7, so the order is creation time) are ranked, the rest aren't returned.
        return $"""
            (SELECT c.entry_id, c.site_id, c.locale, c.type, c.visibility, c.doc, ts_rank_cd(c.v, {tsquery}) AS rank FROM (
                SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, d.doc, {vector} AS v
                FROM {QuerySql.Relation(query.Source)} d
                {join} search_documents s ON d.priority = 0 AND s.site_id IS NOT DISTINCT FROM d.site_id AND s.entry_id = d.entry_id AND s.locale = d.locale
                WHERE (d.site_id = {site} OR d.site_id IS NULL) AND d.locale = {locale}{types}{visibility} AND {vector} @@ {tsquery}
                ORDER BY d.entry_id DESC
                LIMIT {candidates}) c)
            """;
    }

    /// <summary>
    /// The documents nearest the query's embedding (<c>Aronia.Search.Vector</c>'s <c>vector_chunks</c>): the nearest chunks
    /// in the site and locale the reader may see (the HNSW index, scanning on past chunks the filter drops), each document at its nearest
    /// chunk's cosine distance, and only documents the source still has as published (a stack's drafted documents and
    /// takedowns replace them; visibility is the document's own), at most the query's candidates.
    /// </summary>
    private static string Nearest(SearchQuery query, string site, string locale, string types, string visibility, Func<NpgsqlParameter, string> param)
    {
        var target = query.Vector ?? throw new InvalidOperationException("A vector search needs the query's embedding.");
        var ns = Ident(target.ExtensionSchema);
        var embedding = param(new NpgsqlParameter { Value = SearchVectors.Literal(target.Embedding), NpgsqlDbType = NpgsqlDbType.Text }) + $"::{ns}.vector";
        var distance = $"OPERATOR({ns}.<=>)";
        var chunkTypes = types.Replace("d.type", "k.type", StringComparison.Ordinal);
        // The reader's visibility in the nearest-chunk scan itself (each chunk carries its document's as indexed), so a
        // reader who sees few documents isn't left with the candidates others see; the document's own is checked again below.
        var chunkVisibility = visibility.Replace("d.visibility", "k.visibility", StringComparison.Ordinal);
        var documents = param(Sql.Int(target.Candidates));
        var chunks = param(Sql.Int(target.Candidates * 4));
        return $"""
            (SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, d.doc, n.distance
             FROM (SELECT c.site_id, c.entry_id, c.locale, min(c.distance) AS distance
                   FROM (SELECT k.site_id, k.entry_id, k.locale, k.embedding {distance} {embedding} AS distance
                         FROM vector_chunks k
                         WHERE k.locale = {locale} AND (k.site_id = {site} OR k.site_id IS NULL){chunkTypes}{chunkVisibility}
                         ORDER BY k.embedding {distance} {embedding}
                         LIMIT {chunks}) c
                   GROUP BY c.site_id, c.entry_id, c.locale
                   ORDER BY min(c.distance), c.entry_id
                   LIMIT {documents}) n
             JOIN LATERAL (SELECT * FROM {QuerySql.Relation(query.Source)} d
                           WHERE d.entry_id = n.entry_id AND d.locale = n.locale AND d.site_id IS NOT DISTINCT FROM n.site_id) d ON d.priority = 0
             WHERE true{types}{visibility})
            """;
    }

    /// <summary>What a vector search runs first in its transaction: HNSW keeps scanning past chunks the filters drop (pgvector's iterative scans), with a wider candidate list.</summary>
    public const string VectorPrelude = "SET LOCAL hnsw.iterative_scan = relaxed_order; SET LOCAL hnsw.ef_search = 400";


    private static string Ident(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z_][a-z0-9_]*$") ? name : "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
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

