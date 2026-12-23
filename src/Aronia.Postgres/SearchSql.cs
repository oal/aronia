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
    public static string Vector(IReadOnlyDictionary<string, IReadOnlyList<SearchField>> fields) => Vector(fields, QuerySql.LocaleConfig);

    /// <summary>
    /// The words of the document <c>d</c> as written: its search vector in the <c>simple</c> configuration (no stemming, no
    /// stop words), which a prefix search's last word is matched against (<c>search_documents.words</c>).
    /// </summary>
    public static string Words(IReadOnlyDictionary<string, IReadOnlyList<SearchField>> fields) => Vector(fields, Simple);

    private const string Simple = "'simple'::regconfig";

    private static string Vector(IReadOnlyDictionary<string, IReadOnlyList<SearchField>> fields, string config)
    {
        string Weighted(string text, string weight) => $"setweight(to_tsvector({config}, coalesce({text}, '')), '{weight}')";
        var title = Weighted("d.head -> 'sys' ->> 'title'", "A");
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
                var text = field.Nested
                    ? field.RichText ? NestedRichTextText(field) : NestedPlainText(field)
                    : field.RichText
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
        var ts = TsQuery(query, locale, Param);
        var types = query.Types is { Count: > 0 } list ? " AND d.type IN (" + string.Join(", ", list.Select(t => "'" + t.Replace("'", "''", StringComparison.Ordinal) + "'")) + ")" : "";
        var visibility = query.Visibility is { } seen ? VisibilityFilter("d.visibility", Param(Sql.TextArray(seen))) : "";
        var candidates = Param(Sql.Int(MaxCandidates));
        var where = query.Where is null ? null : QuerySql.CompileWhere(query.Where, query.Source, query.SiteId, parameters);
        var fts = query.Mode == SearchMode.Semantic ? null : FullText(query, site, locale, ts, types, visibility, where, candidates);
        var vector = query.Mode == SearchMode.Fts ? null : Nearest(query, site, locale, types, visibility, where, Param);
        // h: the ranked hits (entry_id, site_id, locale, type, visibility, doc, head, priority, rank).
        var from = query.Mode switch
        {
            SearchMode.Fts => $"{fts} h",
            SearchMode.Semantic => $"(SELECT v.entry_id, v.site_id, v.locale, v.type, v.visibility, v.doc, v.head, v.priority, (1 - v.distance)::real AS rank FROM {vector} v) h",
            // Reciprocal rank fusion: each list's rank r (1 first) contributes 1 / (60 + r); a hit in one list only gets one term.
            _ => $"""
                (SELECT coalesce(f.entry_id, v.entry_id) AS entry_id, CASE WHEN f.entry_id IS NULL THEN v.site_id ELSE f.site_id END AS site_id,
                        coalesce(f.locale, v.locale) AS locale, coalesce(f.type, v.type) AS type, coalesce(f.visibility, v.visibility) AS visibility, coalesce(f.doc, v.doc) AS doc, coalesce(f.head, v.head) AS head, coalesce(f.priority, v.priority) AS priority,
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
            var cutDocument = DocumentCutSql.Text("h", "h.type", query.Cut, p => Param(p));
            return ($"SELECT h.entry_id, h.site_id, h.locale, h.type, h.visibility, {cutDocument}, h.rank::text FROM {from} WHERE {keyset} ORDER BY h.rank DESC, h.entry_id LIMIT {limit}", parameters);
        }
        // Snippets are excerpted for the page's hits only, after the limit, and not for the one that says there is another page.
        var shown = Param(Sql.Int(query.Limit));
        var options = Param(Sql.Text($"StartSel={SearchSnippets.Start}, StopSel={SearchSnippets.Stop}, MaxWords=30, MinWords=12, MaxFragments=2, FragmentDelimiter=\" … \""));
        var config = Config(locale);
        // For the section of the snippet (SearchSections). Reading a text's words takes longer than excerpting from it, so the tags
        // are kept with it, and its words, for an unfinished word (Ts.Headline).
        var tags = $"CASE WHEN k.text IS NOT NULL THEN k.tags ELSE {Tags("s.src", config)} END";
        // The text a snippet is excerpted from is kept with the search document (Kept). A document without one there (a stack's
        // draft, or before the indexer has built it) has its text built from the whole stored document, and is sent cut to
        // its searchable fields to place the snippet's section, unless the returned document has them.
        var document = DocumentCutSql.Text("d", "d.type", query.Cut, p => Param(p));
        var snippetCut = query.Cut is null ? null : SnippetCut(query.Fields, query.Cut);
        var snippetDocument = snippetCut is null ? "NULL" : $"CASE WHEN k.text IS NULL AND d.n <= {shown} THEN {DocumentCutSql.Text("d", "d.type", snippetCut, p => Param(p), nullForUnlisted: true)} END";
        // OFFSET 0 keeps the text a row of its own, made once per hit: without it the planner copies its expression into
        // each of its uses (the headline, the prefix's words, the tags), and unpacking or building it is much of the work.
        var sql = $"""
            SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, {document}, d.rank::text, ts_headline({config}, s.src, {ts.Headline}, {options}), {tags}, {snippetDocument},
                   k.outline, CASE WHEN k.outline <> '{SnippetSource.NoOutline}' THEN k.text END
            FROM (SELECT h.entry_id, h.site_id, h.locale, h.type, h.visibility, h.doc, h.head, h.priority, h.rank, row_number() OVER (ORDER BY h.rank DESC, h.entry_id) AS n
                  FROM {from} WHERE {keyset} ORDER BY h.rank DESC, h.entry_id LIMIT {limit}) d
            LEFT JOIN LATERAL {Kept("d", Param(Sql.Text(SearchSections.Stamp(query.Fields))))} k ON d.priority = 0 AND d.n <= {shown}
            CROSS JOIN LATERAL (SELECT CASE WHEN d.n <= {shown} THEN coalesce(k.text, {SnippetText(query.Fields)}) END AS src OFFSET 0) s
            ORDER BY d.rank DESC, d.entry_id
            """;
        return (sql, parameters);
    }

    /// <summary>
    /// The snippet-section cut for the types that need one: those with a rich-text searchable field when the selection
    /// cut omits any searchable field (null when every such type already carries all of them).
    /// </summary>
    private static DocumentFieldCut? SnippetCut(IReadOnlyDictionary<string, IReadOnlyList<SearchField>> fields, DocumentFieldCut cut)
    {
        Dictionary<string, IReadOnlyList<string>?>? map = null;
        foreach (var (type, kept) in cut.Types)
        {
            if (kept is null || !fields.TryGetValue(type, out var searchable) || !searchable.Any(f => f.RichText)
                || searchable.All(f => kept.Contains(f.RootKey, StringComparer.Ordinal)))
            {
                continue;
            }
            map ??= new Dictionary<string, IReadOnlyList<string>?>(StringComparer.Ordinal);
            // A nested searchable field is kept by keeping the entry field that holds it whole; where the selection
            // omitted that, the whole document is sent (it is a draft, or the indexer hasn't built the kept text yet).
            map[type] = searchable.Any(f => f.Nested) ? null : [.. searchable.Select(f => f.Key)];
        }
        return map is null ? null : new DocumentFieldCut(map);
    }

    /// <summary>The values of a nested plain-text search field, in path order, joined by spaces.</summary>
    private static string NestedPlainText(SearchField field) =>
        $"left((SELECT string_agg(v.node #>> '{{}}', ' ' ORDER BY v.n) FROM jsonb_path_query(d.doc -> 'fields', '{JsonPath(field)}') WITH ORDINALITY AS v(node, n)), {SearchSections.SourceLength})";

    /// <summary>The text nodes of a nested rich-text search field's documents, in path and document order, joined by spaces.</summary>
    private static string NestedRichTextText(SearchField field) => $$"""
        left((SELECT string_agg(t.node #>> '{}', ' ' ORDER BY t.n)
         FROM jsonb_path_query(jsonb_path_query_array(d.doc -> 'fields', '{{JsonPath(field)}}'), 'strict $[*].** ? (@.type == "text").text') WITH ORDINALITY AS t(node, n)), {{SearchSections.SourceLength}})
        """;

    /// <summary>The text blocks of a nested rich-text search field's documents, in path and block order, joined by spaces.</summary>
    private static string NestedRichTextBlocks(SearchField field) => $$"""
        left((SELECT string_agg(block.text, ' ' ORDER BY b.n)
         FROM jsonb_path_query(jsonb_path_query_array(d.doc -> 'fields', '{{JsonPath(field)}}'), 'strict $[*].** ? (exists(@.content[*] ? (@.type == "text")))') WITH ORDINALITY AS b(node, n)
         CROSS JOIN LATERAL (
             SELECT string_agg(CASE x.node ->> 'type' WHEN 'text' THEN x.node ->> 'text' WHEN 'hardBreak' THEN ' ' END, '' ORDER BY x.n) AS text
             FROM jsonb_array_elements(b.node -> 'content') WITH ORDINALITY AS x(node, n)
         ) block), {{SearchSections.SourceLength}})
        """;

    /// <summary>The SQL/JSON path to a nested search field's value from a document's <c>fields</c> object.</summary>
    private static string JsonPath(SearchField field)
    {
        var path = new StringBuilder("$");
        foreach (var step in field.Path!)
        {
            switch (step.Kind)
            {
                case SearchStepKind.Key:
                    path.Append(".\"").Append(step.Key!.Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
                    break;
                case SearchStepKind.Items:
                    path.Append("[*]");
                    break;
                case SearchStepKind.ObjectFields:
                    path.Append(".\"fields\"");
                    break;
                case SearchStepKind.Component:
                    path.Append(" ? (@.\"type\" == \"").Append(step.Key!.Replace("\"", "\\\"", StringComparison.Ordinal))
                        .Append("\" && !exists(@.\"ref\") && !exists(@.\"sys\".\"ref\")).\"fields\"");
                    break;
                case SearchStepKind.RichTextComponent:
                    path.Append(".\"content\"[*] ? (@.\"type\" == \"component\" && @.\"attrs\".\"componentType\" == \"")
                        .Append(step.Key!.Replace("\"", "\\\"", StringComparison.Ordinal))
                        .Append("\" && !exists(@.\"attrs\".\"ref\") && !exists(@.\"attrs\".\"sys\".\"ref\")).\"attrs\".\"fields\"");
                    break;
            }
        }
        return path.ToString().Replace("'", "''", StringComparison.Ordinal);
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
    /// The text a snippet of the document <c>d</c> is excerpted from: its type's searchable fields in order (rich text as
    /// its text blocks, a block's text nodes joined as written, blocks by a space), or its title when they are empty, without the
    /// characters a snippet marks matches with, and its first <see cref="SnippetSourceLength"/> characters. The same
    /// text as <see cref="SearchSections.SourceOf(string, IReadOnlyList{SearchField})"/>, which the indexer keeps, for documents without one.
    /// </summary>
    public static string SnippetText(IReadOnlyDictionary<string, IReadOnlyList<SearchField>> fields)
    {
        static string Clean(string text) => $"translate({text}, '{SearchSnippets.Start}{SearchSnippets.Stop}', '')";
        var title = Clean("coalesce(d.head -> 'sys' ->> 'title', '')");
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
                if (field.Nested)
                {
                    return field.RichText ? NestedRichTextBlocks(field) : NestedPlainText(field);
                }
                return field.RichText
                    ? $"""
                      (SELECT string_agg((SELECT string_agg(CASE x.node ->> 'type' WHEN 'text' THEN x.node ->> 'text' WHEN 'hardBreak' THEN ' ' END, '' ORDER BY x.n)
                                          FROM jsonb_array_elements(b.node -> 'content') WITH ORDINALITY AS x(node, n)), ' ' ORDER BY b.n)
                       FROM jsonb_path_query(d.doc -> 'fields' -> '{key}', 'strict $.** ? (exists(@.content[*] ? (@.type == "text")))') WITH ORDINALITY AS b(node, n))
                      """
                    : $"(d.doc -> 'fields' ->> '{key}')";
            });
            cases.Append(" WHEN '").Append(type.Replace("'", "''", StringComparison.Ordinal)).Append("' THEN coalesce(nullif(")
                .Append(Clean($"concat_ws(' ', {string.Join(", ", parts)})")).Append(", ''), ").Append(title).Append(')');
        }
        return $"left({(cases.Length == 0 ? title : $"CASE d.type{cases} ELSE {title} END")}, {SnippetSourceLength})";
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
    /// configuration once (a constant for the planner, so the GIN indexes apply).
    /// </summary>
    private static Ts TsQuery(SearchQuery query, string locale, Func<NpgsqlParameter, string> param)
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
                      FROM (SELECT x.lexeme FROM unnest(CASE WHEN k.text IS NOT NULL THEN k.words ELSE to_tsvector({Simple}, s.src) END) x WHERE starts_with(x.lexeme, lower({word})) LIMIT 32) u), {starts})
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
    /// Full-text matches of the source in the site and locale, with their rank. A published document is matched through
    /// its search document (the GIN index); a stack's drafted ones by the vector computed from them.
    /// </summary>
    private static string FullText(SearchQuery query, string site, string locale, Ts ts, string types, string visibility, string? where, string candidates)
    {
        var vector = query.Source is PublishedSource
            ? "s.tsv"
            : $"(CASE WHEN d.priority = 0 THEN s.tsv ELSE {Vector(query.Fields)} END)";
        // The words as written only for a prefix search (a stack's drafted documents' computed, as their stems are).
        var words = query.Prefix is null ? "NULL::tsvector" : query.Source is PublishedSource
            ? "s.words"
            : $"(CASE WHEN d.priority = 0 THEN s.words ELSE {Words(query.Fields)} END)";
        // Both at once, so neither is looked for in what the other put in.
        static string Over(string sql, string v, string w) => System.Text.RegularExpressions.Regex.Replace(sql, "\\{[vw]\\}", m => m.Value == "{v}" ? v : w);
        var join = query.Source is PublishedSource ? "JOIN" : "LEFT JOIN";
        // Ranking reads every match's vector, so a word most documents contain would rank the whole site: the newest
        // MaxCandidates matches (ids are UUIDv7, so the order is creation time) are ranked, the rest aren't returned.
        return $"""
            (SELECT c.entry_id, c.site_id, c.locale, c.type, c.visibility, c.doc, c.head, c.priority, {Over(ts.Rank, "c.v", "c.w")} AS rank FROM (
                SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, d.doc, d.head, d.priority, {vector} AS v, {words} AS w
                FROM {QuerySql.Relation(query.Source)} d
                {join} search_documents s ON d.priority = 0 AND s.site_id IS NOT DISTINCT FROM d.site_id AND s.entry_id = d.entry_id AND s.locale = d.locale
                WHERE (d.site_id = {site} OR d.site_id IS NULL) AND d.locale = {locale}{types}{visibility}{(where is null ? "" : " AND " + where)} AND {Over(ts.Where, vector, words)}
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
    private static string Nearest(SearchQuery query, string site, string locale, string types, string visibility, string? where, Func<NpgsqlParameter, string> param)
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
        // nearest scan or in the documents that reach the HNSW result.
        var chunkWhere = where is null ? "" : $"""
            AND EXISTS (SELECT 1 FROM {QuerySql.Relation(query.Source)} d
                        WHERE d.entry_id = k.entry_id AND d.locale = k.locale AND d.site_id IS NOT DISTINCT FROM k.site_id
                          AND d.priority = 0 AND {where})
            """;
        var documents = param(Sql.Int(target.Candidates));
        var chunks = param(Sql.Int(target.Candidates * 4));
        // Without a filter the nearest-chunk scan is the HNSW index's own. With a filter, HNSW stops after
        // hnsw.max_scan_tuples tuples, so a selective filter can come back short; when the approximate scan returns
        // fewer rows than its limit, the exact branch ranks every matching chunk and its rows alone are used. Its OFFSET 0
        // keeps the filter before the sort: the planner can't use the index, nor sort every chunk and look up each one's
        // document in turn. A full approximate result keeps the first branch, and the exact one is never executed.
        var scan = $"""
            SELECT k.site_id, k.entry_id, k.locale, k.embedding {distance} {embedding} AS distance
            FROM vector_chunks k
            WHERE k.locale = {locale} AND (k.site_id = {site} OR k.site_id IS NULL){chunkTypes}{chunkVisibility}{chunkWhere}
            """;
        var nearest = where is null
            ? $"""
                (SELECT c.site_id, c.entry_id, c.locale, min(c.distance) AS distance
                 FROM ({scan}
                       ORDER BY k.embedding {distance} {embedding}
                       LIMIT {chunks}) c
                 GROUP BY c.site_id, c.entry_id, c.locale
                 ORDER BY min(c.distance), c.entry_id
                 LIMIT {documents})
                """
            : $"""
                (WITH approx AS MATERIALIZED (
                     {scan}
                     ORDER BY k.embedding {distance} {embedding}
                     LIMIT {chunks}
                 ),
                 exact AS (
                     SELECT m.* FROM (
                         {scan}
                           AND (SELECT count(*) FROM approx) < {chunks}
                         OFFSET 0) m
                     ORDER BY m.distance
                     LIMIT {chunks}
                 )
                 SELECT c.site_id, c.entry_id, c.locale, min(c.distance) AS distance
                 FROM (SELECT * FROM approx WHERE (SELECT count(*) FROM approx) >= {chunks}
                       UNION ALL
                       SELECT * FROM exact) c
                 GROUP BY c.site_id, c.entry_id, c.locale
                 ORDER BY min(c.distance), c.entry_id
                 LIMIT {documents})
                """;
        return $"""
            (SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, d.doc, d.head, d.priority, n.distance
             FROM {nearest} n
             JOIN LATERAL (SELECT * FROM {QuerySql.Relation(query.Source)} d
                           WHERE d.entry_id = n.entry_id AND d.locale = n.locale AND d.site_id IS NOT DISTINCT FROM n.site_id) d ON d.priority = 0
             WHERE true{types}{visibility})
            """;
    }

    /// <summary>What a vector search runs first in its transaction: HNSW keeps scanning past chunks the filters drop (pgvector's iterative scans), with a wider candidate list.</summary>
    public const string VectorPrelude = "SET LOCAL hnsw.iterative_scan = relaxed_order; SET LOCAL hnsw.ef_search = 400";


    private static string Ident(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, @"^[a-z_][a-z0-9_]*\z") ? name : "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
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

